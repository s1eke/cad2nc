using System.Globalization;
using ACadSharp.Entities;
using ACadSharp.Tables;
using CSMath;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Valid;

namespace Cad2Nc.Core;

internal readonly record struct CadVector(double X, double Y, double Z)
{
    public static CadVector From(XYZ p) => new(p.X, p.Y, p.Z);
    public static CadVector operator +(CadVector a, CadVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static CadVector operator -(CadVector a, CadVector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static CadVector operator *(CadVector a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public CadVector Normalized() => Length > 1e-15 && double.IsFinite(Length)
        ? this * (1 / Length) : throw new CadImportException("CAD normal is zero or invalid.");
    public static CadVector Cross(CadVector a, CadVector b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
}

/// <summary>Double precision affine transform: columns are transformed basis vectors.</summary>
internal readonly record struct CadTransform(CadVector X, CadVector Y, CadVector Z, CadVector Origin)
{
    public static CadTransform Identity => new(new(1, 0, 0), new(0, 1, 0), new(0, 0, 1), default);
    public CadVector Vector(CadVector p) => X * p.X + Y * p.Y + Z * p.Z;
    public CadVector Point(CadVector p) => Vector(p) + Origin;
    public CadTransform Then(CadTransform child) => new(Vector(child.X), Vector(child.Y), Vector(child.Z), Point(child.Origin));
    public static CadTransform Scale(double x, double y, double z) => new(new(x, 0, 0), new(0, y, 0), new(0, 0, z), default);
    public static CadTransform Translation(CadVector p) => Identity with { Origin = p };
    public static CadTransform Rotation(double angle) => new(new(Math.Cos(angle), Math.Sin(angle), 0), new(-Math.Sin(angle), Math.Cos(angle), 0), new(0, 0, 1), default);
    public static CadTransform Ocs(XYZ normal)
    {
        var z = CadVector.From(normal).Normalized();
        // AutoCAD arbitrary-axis algorithm (the 1/64 threshold is part of the format).
        var x = CadVector.Cross(Math.Abs(z.X) < 1.0 / 64 && Math.Abs(z.Y) < 1.0 / 64
            ? new(0, 1, 0) : new(0, 0, 1), z).Normalized();
        return new(x, CadVector.Cross(z, x), z, default);
    }
}

internal sealed record CadLineRecord(string Layer, string EntityType, string Handle, LineString Line);

/// <summary>
/// Interprets source primitives without ACadSharp's Explode/PolygonalVertexes helpers.
/// Tolerances are evaluated after every block/OCS/unit transform, in millimetres.
/// </summary>
internal sealed class CadEntityFlattener
{
    // The public tolerance is a maximum, not a requirement to spend the entire budget.
    // Finer machining curves keep chord-corner artifacts compatible with the 0.001 mm
    // NC grid and conservative cutter-envelope/narrow-feature checks.
    private const double CurvePrecisionCap = 0.01;
    private const string ResourceLimitKey = "Cad2Nc.ResourceLimit";
    private readonly ImportOptions options;
    private readonly CancellationToken cancellationToken;
    private readonly GeometryFactory factory = new();
    private readonly List<CadLineRecord> lines = [];
    private readonly List<Diagnostic> diagnostics = [];
    private readonly Dictionary<string, int> ignored = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> degenerateSkippedByType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> proxySkipped = new(StringComparer.Ordinal);
    private readonly HashSet<string> unresolvedXrefNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SelfIntersectionAggregate> selfIntersectingByLayer = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Layer, string Type), InvalidEntityAggregate> invalidEntitiesByLayerType = new();
    private int visitedEntities, vertexCount, closedCount;
    private int unresolvedXrefCount, splineFitDeduplicatedCount, backtrackCleanedCount;
    private double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
    public IReadOnlyDictionary<string, int> Ignored => ignored;
    public IReadOnlyList<Diagnostic> Diagnostics => diagnostics;
    public double Elevation => double.IsFinite(minZ) ? (minZ + maxZ) * .5 : 0;

    private sealed record SelfIntersectionAggregate(string FirstType, ulong FirstHandle, double FirstX, double FirstY, int Count);
    private sealed record InvalidEntityAggregate(ulong FirstHandle, string FirstReason, int Count);

    public CadEntityFlattener(ImportOptions options, CancellationToken cancellationToken)
    {
        this.options = options;
        this.cancellationToken = cancellationToken;
    }

    public List<CadLineRecord> Flatten(ACadSharp.CadDocument document, double scale)
    {
        var transform = CadTransform.Scale(scale, scale, scale);
        var blocks = new HashSet<BlockRecord>(ReferenceEqualityComparer.Instance);
        var defaultLayer = document.Layers.FirstOrDefault(l => l.Name == "0");
        foreach (var entity in document.Entities) Expand(entity, transform, "0", defaultLayer, blocks, 0);
        if (double.IsFinite(minZ) && double.IsFinite(maxZ) && maxZ - minZ > ZTolerance && !options.TolerantRecovery)
            throw new CadImportException("Machining entities lie on multiple Z planes; partial NC output is not allowed.");
        FlushDiagnostics();
        return lines;
    }

    private double ZTolerance => Math.Max(1e-6, Math.Max(options.FlatteningTolerance, options.SnapTolerance));
    private double CurveTolerance => Math.Min(options.FlatteningTolerance, CurvePrecisionCap);

    private static void ThrowResourceLimit(string message)
    {
        var ex = new CadImportException(message);
        ex.Data[ResourceLimitKey] = true;
        throw ex;
    }

    private static bool IsResourceLimit(CadImportException ex) =>
        ex.Data.Contains(ResourceLimitKey);

    private static bool IsLayerHidden(Layer? layer) =>
        layer is not null && (!layer.IsOn || layer.Flags.HasFlag(LayerFlags.Frozen));

    private static string FormatZDelta(double delta) =>
        delta >= 0.01
            ? delta.ToString("F2", CultureInfo.InvariantCulture)
            : delta.ToString("G4", CultureInfo.InvariantCulture);

    private void RecordDegenerateSkipped(string type)
    {
        var key = string.IsNullOrWhiteSpace(type) ? "ENTITY" : type;
        degenerateSkippedByType[key] = degenerateSkippedByType.GetValueOrDefault(key) + 1;
    }

    private void RecordUnresolvedXref(string? blockName, string? xrefPath)
    {
        unresolvedXrefCount++;
        var label = !string.IsNullOrWhiteSpace(blockName)
            ? blockName
            : !string.IsNullOrWhiteSpace(xrefPath) ? Path.GetFileName(xrefPath) : null;
        if (!string.IsNullOrWhiteSpace(label) && unresolvedXrefNames.Count < 16)
            unresolvedXrefNames.Add(label);
    }

    private void RecordProxySkipped(string type)
    {
        var key = string.IsNullOrWhiteSpace(type) ? "PROXY" : type;
        proxySkipped[key] = proxySkipped.GetValueOrDefault(key) + 1;
    }

    private void RecordSelfIntersectingSkipped(string layer, string type, ulong handle, double x, double y)
    {
        if (selfIntersectingByLayer.TryGetValue(layer, out var existing))
            selfIntersectingByLayer[layer] = existing with { Count = existing.Count + 1 };
        else
            selfIntersectingByLayer[layer] = new(type, handle, x, y, 1);
    }

    private void RecordInvalidEntitySkipped(string layer, string type, ulong handle, string reason)
    {
        var key = (layer, type);
        if (invalidEntitiesByLayerType.TryGetValue(key, out var existing))
            invalidEntitiesByLayerType[key] = existing with { Count = existing.Count + 1 };
        else
            invalidEntitiesByLayerType[key] = new(handle, reason, 1);
    }

    private void FlushDiagnostics()
    {
        diagnostics.Clear();
        if (options.TolerantRecovery && double.IsFinite(minZ) && double.IsFinite(maxZ) && maxZ - minZ > ZTolerance)
        {
            diagnostics.Add(new(
                "geometry.multi_z_projected",
                $"图纸包含多个不同 Z 标高（差值 {FormatZDelta(maxZ - minZ)} mm），已按 2D 开料投影到 XY 平面；请核对预览并确认加工深度。",
                DiagnosticSeverity.Warning,
                RequiresConfirmation: true));
        }

        if (unresolvedXrefCount > 0)
        {
            var message = unresolvedXrefNames.Count > 0
                ? $"已跳过未解析的外部参照（XREF）图块（{string.Join("、", unresolvedXrefNames.Order(StringComparer.Ordinal).Take(5))}），请确认不包含待加工轮廓。"
                : "已跳过未解析的外部参照（XREF）图块，请确认不包含待加工轮廓。";
            diagnostics.Add(new(
                "geometry.unresolved_xref",
                message,
                DiagnosticSeverity.Warning,
                RequiresConfirmation: true,
                Count: unresolvedXrefCount));
        }

        if (proxySkipped.Count > 0)
        {
            var total = proxySkipped.Values.Sum();
            var summary = string.Join("，", proxySkipped
                .OrderByDescending(p => p.Value)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Take(8)
                .Select(p => $"{p.Key} × {p.Value}"));
            diagnostics.Add(new(
                "geometry.proxy_skipped",
                $"已跳过不支持的代理/扩展实体（如天正或自定义对象）：{summary}；请确认不包含待加工轮廓。",
                DiagnosticSeverity.Warning,
                RequiresConfirmation: true,
                Count: total));
        }

        foreach (var (layer, agg) in selfIntersectingByLayer
            .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Key, StringComparer.Ordinal))
        {
            var xText = agg.FirstX.ToString("F2", CultureInfo.InvariantCulture);
            var yText = agg.FirstY.ToString("F2", CultureInfo.InvariantCulture);
            var message = agg.Count == 1
                ? $"图层「{layer}」实体 {agg.FirstType} ({agg.FirstHandle:X}) 存在自交（位于 ({xText}, {yText})），已隔离跳过，请对照原图确认。"
                : $"图层「{layer}」共 {agg.Count} 个实体存在自交（首个为 {agg.FirstType} ({agg.FirstHandle:X})，位于 ({xText}, {yText})），已隔离跳过，请对照原图确认。";
            diagnostics.Add(new(
                "geometry.self_intersecting_skipped",
                message,
                DiagnosticSeverity.Warning,
                RequiresConfirmation: true,
                Count: agg.Count));
        }

        foreach (var ((layer, type), agg) in invalidEntitiesByLayerType
            .OrderBy(p => p.Key.Layer, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Key.Layer, StringComparer.Ordinal)
            .ThenBy(p => p.Key.Type, StringComparer.Ordinal))
        {
            var message = agg.Count == 1
                ? $"图层「{layer}」实体 {type} ({agg.FirstHandle:X}) 几何无效（{agg.FirstReason}），已跳过，请对照原图确认。"
                : $"图层「{layer}」共 {agg.Count} 个 {type} 实体几何无效（首个 {agg.FirstHandle:X}：{agg.FirstReason}），已跳过，请对照原图确认。";
            diagnostics.Add(new(
                "geometry.invalid_entity_skipped",
                message,
                DiagnosticSeverity.Warning,
                RequiresConfirmation: true,
                Count: agg.Count));
        }

        if (degenerateSkippedByType.Count > 0)
        {
            var total = degenerateSkippedByType.Values.Sum();
            var summary = string.Join("，", degenerateSkippedByType
                .OrderByDescending(p => p.Value)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Take(8)
                .Select(p => $"{p.Key} × {p.Value}"));
            diagnostics.Add(new(
                "geometry.degenerate_skipped",
                $"已跳过 {total} 处零长度或退化几何体（{summary}）。",
                DiagnosticSeverity.Information,
                Count: total));
        }

        if (splineFitDeduplicatedCount > 0)
        {
            diagnostics.Add(new(
                "geometry.spline_fit_deduplicated",
                $"已合并样条曲线中 {splineFitDeduplicatedCount} 处重合拟合点。",
                DiagnosticSeverity.Information,
                Count: splineFitDeduplicatedCount));
        }

        if (backtrackCleanedCount > 0)
        {
            diagnostics.Add(new(
                "geometry.backtrack_cleaned",
                $"已清理多段线中 {backtrackCleanedCount} 处零宽折返尖刺。",
                DiagnosticSeverity.Information,
                Count: backtrackCleanedCount));
        }
    }

    private void Expand(Entity entity, CadTransform transform, string inheritedLayer, Layer? inheritedLayerRecord, HashSet<BlockRecord> visiting, int depth)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (++visitedEntities > options.Limits.MaxMachiningEntities)
            ThrowResourceLimit("Drawing exceeds the machining entities resource limit.");
        if (entity.IsInvisible) return;
        var ownLayer = entity.Layer;
        var effectiveLayer = ownLayer is null || ownLayer.Name == "0"
            ? inheritedLayerRecord ?? ownLayer
            : ownLayer;
        var layer = effectiveLayer?.Name ?? inheritedLayer;
        if (IsLayerHidden(effectiveLayer)) return;

        try
        {
            if (entity is Insert insert)
            {
                ExpandInsert(insert, transform, layer, effectiveLayer, visiting, depth);
                return;
            }

            ExpandPrimitive(entity, transform, layer);
        }
        catch (CadImportException ex) when (options.TolerantRecovery && !IsResourceLimit(ex))
        {
            var type = string.IsNullOrWhiteSpace(entity.ObjectName) ? entity.GetType().Name : entity.ObjectName;
            RecordInvalidEntitySkipped(layer, type, entity.Handle, ex.Message);
        }
    }

    private void ExpandInsert(Insert insert, CadTransform transform, string layer, Layer? effectiveLayer, HashSet<BlockRecord> visiting, int depth)
    {
        var block = insert.Block;
        if (block is null || ((int)block.BlockEntity.Flags & 12) != 0 || block.IsUnloaded ||
            !string.IsNullOrWhiteSpace(block.BlockEntity.XRefPath))
        {
            if (!options.TolerantRecovery)
                throw new CadImportException($"Unresolved external-reference INSERT {insert.Handle:X}.");
            RecordUnresolvedXref(block?.Name, block?.BlockEntity.XRefPath);
            return;
        }
        if (depth >= options.Limits.MaxInsertDepth || !visiting.Add(block))
            ThrowResourceLimit($"Cyclic or excessively nested INSERT {insert.Handle:X}.");
        try
        {
            if (new[] { insert.XScale, insert.YScale, insert.ZScale }.Any(v => !double.IsFinite(v) || v == 0))
                throw new CadImportException($"Invalid scale in INSERT {insert.Handle:X}.");
            var rows = Math.Max(1, (int)insert.RowCount);
            var columns = Math.Max(1, (int)insert.ColumnCount);
            if ((long)rows * columns > options.Limits.MaxMachiningEntities)
                ThrowResourceLimit("INSERT array exceeds the machining entities resource limit.");
            if (!double.IsFinite(insert.Rotation) ||
                (rows > 1 && !double.IsFinite(insert.RowSpacing)) ||
                (columns > 1 && !double.IsFinite(insert.ColumnSpacing)))
                throw new CadImportException($"Invalid placement in INSERT {insert.Handle:X}.");
            var placement = transform.Then(CadTransform.Ocs(insert.Normal))
                .Then(CadTransform.Translation(CadVector.From(insert.InsertPoint)))
                .Then(CadTransform.Rotation(insert.Rotation));
            for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
            {
                // Array spacing is rotated but is not multiplied by the insertion scale.
                var cell = placement.Then(CadTransform.Translation(new(column * insert.ColumnSpacing, row * insert.RowSpacing, 0)))
                    .Then(CadTransform.Scale(insert.XScale, insert.YScale, insert.ZScale))
                    .Then(CadTransform.Translation(CadVector.From(block.BlockEntity.BasePoint) * -1));
                foreach (var child in block.Entities) Expand(child, cell, layer, effectiveLayer, visiting, depth + 1);
            }
        }
        finally
        {
            visiting.Remove(block);
        }
    }

    private void ExpandPrimitive(Entity entity, CadTransform transform, string layer)
    {
        List<CadVector>? points;
        var closed = false;
        var recordedDegenerate = false;
        switch (entity)
        {
            case Line line:
                points = [transform.Point(CadVector.From(line.StartPoint)), transform.Point(CadVector.From(line.EndPoint))];
                break;
            case Arc arc:
                points = CirclePoints(arc, transform, arc.StartAngle, PositiveSweep(arc.StartAngle, arc.EndAngle));
                break;
            case Circle circle:
                points = CirclePoints(circle, transform, 0, Math.Tau); closed = true;
                break;
            case Ellipse ellipse:
                var major = CadVector.From(ellipse.MajorAxisEndPoint);
                var minor = CadVector.Cross(CadVector.From(ellipse.Normal).Normalized(), major) * ellipse.RadiusRatio;
                if (!(major.Length > 0) || !(ellipse.RadiusRatio > 0) || !double.IsFinite(ellipse.RadiusRatio))
                    throw new CadImportException($"Invalid ELLIPSE {entity.Handle:X}.");
                closed = ellipse.IsFullEllipse;
                points = ParametricArc(transform.Point(CadVector.From(ellipse.Center)), transform.Vector(major), transform.Vector(minor),
                    ellipse.StartParameter, closed ? Math.Tau : PositiveSweep(ellipse.StartParameter, ellipse.EndParameter));
                break;
            case LwPolyline polyline:
                CheckControlCount(polyline.Vertices.Count);
                closed = polyline.IsClosed;
                points = PolylinePoints(polyline.Vertices.Select(v => (new CadVector(v.Location.X, v.Location.Y, polyline.Elevation), v.Bulge)).ToArray(),
                    closed, transform.Then(CadTransform.Ocs(polyline.Normal)), entity.ObjectName, ref recordedDegenerate);
                break;
            case Polyline2D polyline:
                CheckControlCount(polyline.Vertices.Count);
                closed = polyline.IsClosed;
                // Legacy DXF fitted POLYLINE records already contain the stored vertex/bulge
                // path. Preserve that representation instead of refitting the vertices, while
                // skipping spline-frame control vertices (DXF group 70 bit 16) that belong
                // to the control polygon rather than the fitted curve.
                var splineFit = ((int)polyline.Flags & 4) != 0;
                var vertices2d = (splineFit
                    ? polyline.Vertices.Where(v => ((int)v.Flags & 16) == 0)
                    : polyline.Vertices)
                    .Select(v => (new CadVector(v.Location.X, v.Location.Y, polyline.Elevation), v.Bulge))
                    .ToArray();
                points = PolylinePoints(vertices2d, closed, transform.Then(CadTransform.Ocs(polyline.Normal)), entity.ObjectName, ref recordedDegenerate);
                break;
            case Polyline3D polyline:
                CheckControlCount(polyline.Vertices.Count);
                closed = polyline.IsClosed;
                points = polyline.Vertices.Select(v => transform.Point(CadVector.From(v.Location))).ToList();
                break;
            case Spline spline:
                points = SplinePoints(spline, transform);
                closed = spline.IsClosed || (points.Count > 2 && (points[0] - points[^1]).Length < 1e-9);
                if (closed && points.Count > 1 && (points[0] - points[^1]).Length > CurveTolerance)
                    throw new CadImportException($"Closed SPLINE {entity.Handle:X} has inconsistent endpoints.");
                break;
            default:
                var type = entity.ObjectName;
                if (string.IsNullOrWhiteSpace(type))
                    type = entity is UnknownEntity unknown && !string.IsNullOrWhiteSpace(unknown.DxfClass?.DxfName)
                        ? unknown.DxfClass.DxfName
                        : entity.GetType().Name;
                var isUnknownOrProxy = entity is UnknownEntity or ProxyEntity ||
                    type.Contains("UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("PROXY", StringComparison.OrdinalIgnoreCase);
                // Unknown/proxy entities may contain a machining boundary; never silently drop them.
                if (isUnknownOrProxy)
                {
                    if (!options.TolerantRecovery)
                        throw new CadImportException($"Unsupported machining entity {type} {entity.Handle:X}; source geometry must be resolved before import.");
                    RecordProxySkipped(type);
                    return;
                }
                ignored[type] = ignored.GetValueOrDefault(type) + 1;
                return;
        }
        AddLine(points, closed, layer, entity.ObjectName, entity.Handle, recordedDegenerate);
    }

    private void CheckControlCount(int count)
    {
        if (count > options.Limits.MaxEntityVertices)
            ThrowResourceLimit("CAD entity exceeds the control vertex resource limit.");
    }

    private static bool WithinBacktrackTolerance(Coordinate a, Coordinate b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy <= 1e-18;
    }

    private List<Coordinate> CleanBacktracks(List<Coordinate> coordinates)
    {
        var cleaned = new List<Coordinate>(coordinates.Count);
        var removed = 0;
        foreach (var pt in coordinates)
        {
            if (cleaned.Count > 0 && WithinBacktrackTolerance(cleaned[^1], pt))
                continue;
            if (cleaned.Count >= 2 && WithinBacktrackTolerance(cleaned[^2], pt))
            {
                cleaned.RemoveAt(cleaned.Count - 1);
                removed++;
                continue;
            }
            cleaned.Add(pt);
        }

        var isRing = cleaned.Count >= 4 && WithinBacktrackTolerance(cleaned[0], cleaned[^1]);
        if (isRing)
        {
            var start = 0;
            var end = cleaned.Count - 1;
            while (end - start >= 3 && WithinBacktrackTolerance(cleaned[start + 1], cleaned[end - 1]))
            {
                start++;
                end--;
                removed++;
            }
            if (start > 0)
                cleaned = cleaned.GetRange(start, end - start + 1);
            if (cleaned.Count == 3 && WithinBacktrackTolerance(cleaned[0], cleaned[^1]))
            {
                cleaned.RemoveRange(1, 2);
                removed++;
            }
            else if (cleaned.Count >= 4 && !cleaned[0].Equals2D(cleaned[^1]))
            {
                cleaned[^1] = cleaned[0].Copy();
            }
        }
        else if (cleaned.Count == 3 && WithinBacktrackTolerance(cleaned[0], cleaned[^1]))
        {
            cleaned.RemoveRange(1, 2);
            removed++;
        }

        if (removed > 0) backtrackCleanedCount += removed;
        return cleaned;
    }

    private void AddLine(List<CadVector> points, bool closed, string layer, string type, ulong handle, bool recordedDegenerate = false)
    {
        if (points.Count == 0)
        {
            if (!recordedDegenerate) RecordDegenerateSkipped(type);
            return;
        }
        ValidateBounds(points);
        if (points.Count < 2)
        {
            if (!recordedDegenerate) RecordDegenerateSkipped(type);
            return;
        }
        var zlo = points.Min(p => p.Z); var zhi = points.Max(p => p.Z);
        if (zhi - zlo > ZTolerance && !options.TolerantRecovery)
            throw new CadImportException($"Non-planar {type} {handle:X} cannot be projected to XY.");
        var coordinates = new List<Coordinate>(points.Count + 1);
        foreach (var p in points)
        {
            if (coordinates.Count == 0 || Math.Abs(coordinates[^1].X - p.X) > 1e-10 || Math.Abs(coordinates[^1].Y - p.Y) > 1e-10)
                coordinates.Add(new Coordinate(p.X, p.Y));
        }
        if (closed && coordinates.Count > 2 && !coordinates[0].Equals2D(coordinates[^1])) coordinates.Add(coordinates[0].Copy());
        if (options.TolerantRecovery && coordinates.Count >= 3)
            coordinates = CleanBacktracks(coordinates);
        if (coordinates.Count < 2)
        {
            if (!recordedDegenerate) RecordDegenerateSkipped(type);
            return;
        }
        minZ = Math.Min(minZ, zlo); maxZ = Math.Max(maxZ, zhi);
        if (closed && ++closedCount > options.Limits.MaxClosedContours)
            ThrowResourceLimit("Drawing exceeds the closed contours resource limit.");
        ReserveVertices(coordinates.Count);
        var geometry = factory.CreateLineString(coordinates.ToArray());
        if (!geometry.IsSimple)
        {
            if (!options.TolerantRecovery)
                throw new CadImportException($"Self-intersecting {type} {handle:X} on layer '{layer}'.");
            var location = IsSimpleOp.GetNonSimpleLocation(geometry) ?? geometry.EnvelopeInternal.Centre;
            RecordSelfIntersectingSkipped(layer, type, handle, location.X, location.Y);
            return;
        }
        if (geometry.Length > 1e-9) lines.Add(new(layer, type, handle.ToString("X"), geometry));
        else if (!recordedDegenerate) RecordDegenerateSkipped(type);
    }

    private void ReserveVertices(int count)
    {
        if (count > options.Limits.MaxEntityVertices || (long)vertexCount + count > options.Limits.MaxDocumentVertices)
            ThrowResourceLimit("Drawing exceeds the flattened vertices resource limit.");
        vertexCount += count;
    }

    private void CheckPendingVertices(int count)
    {
        if (count > options.Limits.MaxEntityVertices || (long)vertexCount + count > options.Limits.MaxDocumentVertices)
            ThrowResourceLimit("Drawing exceeds the flattened vertices resource limit.");
    }

    private void ValidateBounds(IEnumerable<CadVector> points)
    {
        var loX = double.PositiveInfinity; var loY = double.PositiveInfinity;
        var hiX = double.NegativeInfinity; var hiY = double.NegativeInfinity;
        foreach (var p in points)
        {
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z) ||
                Math.Max(Math.Abs(p.X), Math.Max(Math.Abs(p.Y), Math.Abs(p.Z))) > options.Limits.MaxAbsoluteCoordinate)
                throw new CadImportException("Entity exceeds supported CAD physical bounds.");
            loX = Math.Min(loX, p.X); hiX = Math.Max(hiX, p.X);
            loY = Math.Min(loY, p.Y); hiY = Math.Max(hiY, p.Y);
        }
        if (hiX - loX > options.Limits.MaxSpan || hiY - loY > options.Limits.MaxSpan)
            throw new CadImportException("Entity exceeds supported CAD physical bounds.");
    }

    private static double PositiveSweep(double start, double end)
    {
        var sweep = (end - start) % Math.Tau;
        return sweep <= 0 ? sweep + Math.Tau : sweep;
    }

    private List<CadVector> CirclePoints(Circle circle, CadTransform transform, double start, double sweep)
    {
        if (!(circle.Radius > 0) || !double.IsFinite(circle.Radius)) throw new CadImportException("Invalid circle/arc radius.");
        var ocs = transform.Then(CadTransform.Ocs(circle.Normal));
        return ParametricArc(ocs.Point(CadVector.From(circle.Center)), ocs.Vector(new(circle.Radius, 0, 0)),
            ocs.Vector(new(0, circle.Radius, 0)), start, sweep);
    }

    private List<CadVector> ParametricArc(CadVector center, CadVector u, CadVector v, double start, double sweep)
    {
        if (!double.IsFinite(start) || !double.IsFinite(sweep)) throw new CadImportException("Invalid curve parameters.");
        CadVector Evaluate(double angle) => center + u * Math.Cos(angle) + v * Math.Sin(angle);
        // Analytic extrema are checked before any tessellation allocation, including Z extrema.
        var extrema = new List<CadVector> { Evaluate(start), Evaluate(start + sweep) };
        var extremaFractions = new List<double>();
        foreach (var angle in new[] { Math.Atan2(v.X, u.X), Math.Atan2(v.Y, u.Y), Math.Atan2(v.Z, u.Z) })
        foreach (var candidate in new[] { angle, angle + Math.PI })
        {
            var delta = (candidate - start) % Math.Tau; if (delta < 0) delta += Math.Tau;
            if (Math.Abs(sweep) >= Math.Tau - 1e-12 || (sweep >= 0 ? delta <= sweep : (delta == 0 || delta - Math.Tau >= sweep)))
            {
                extrema.Add(Evaluate(candidate));
                var distance = sweep >= 0 ? delta : delta == 0 ? 0 : delta - Math.Tau;
                extremaFractions.Add(distance / sweep);
            }
        }
        ValidateBounds(extrema);
        var zExtremaLo = extrema.Min(p => p.Z);
        var zExtremaHi = extrema.Max(p => p.Z);
        if (zExtremaHi - zExtremaLo > ZTolerance)
        {
            if (!options.TolerantRecovery)
                throw new CadImportException("Non-planar curve cannot be projected to XY.");
            minZ = Math.Min(minZ, zExtremaLo);
            maxZ = Math.Max(maxZ, zExtremaHi);
        }
        var radiusBound = Math.Sqrt(u.Length * u.Length + v.Length * v.Length);
        var step = Math.Min(Math.PI / 2, 2 * Math.Acos(Math.Clamp(1 - CurveTolerance / Math.Max(radiusBound, 1e-300), -1, 1)));
        if (!(step > 0)) ThrowResourceLimit("Curve requires too many flattened vertices.");
        var required = Math.Ceiling(Math.Abs(sweep) / step);
        if (!double.IsFinite(required) || required + 1 > options.Limits.MaxEntityVertices)
            ThrowResourceLimit("Curve exceeds the flattened vertices resource limit.");
        var segments = Math.Max(1, (int)required);
        CheckPendingVertices(segments + 1 + extremaFractions.Count);
        var fullCircle = Math.Abs(Math.Abs(sweep) - Math.Tau) < 1e-12;
        var samples = new List<(double T, int Priority)>(segments + 1 + extremaFractions.Count) { (0.0, 2) };
        for (var i = 1; i < segments; i++)
            samples.Add(((double)i / segments, 0));
        samples.Add((1.0, 2));
        foreach (var fraction in extremaFractions)
            if (fraction > 0 && fraction < 1) samples.Add((fraction, 1));
        samples.Sort((a, b) =>
        {
            var cmp = a.T.CompareTo(b.T);
            return cmp != 0 ? cmp : b.Priority.CompareTo(a.Priority);
        });
        // Prevent extremum insertion from creating sub-0.001 mm micro-segments
        // next to uniform samples while preserving exact endpoints and extrema.
        var minSpacing = Math.Min(0.002, radiusBound * 0.25);
        var minSpacingSq = minSpacing * minSpacing;
        static double DistanceXySq(CadVector a, CadVector b)
        {
            var dx = a.X - b.X; var dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }
        var kept = new List<(CadVector Point, int Priority)>(samples.Count);
        foreach (var sample in samples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var point = sample.T == 1.0 && fullCircle && kept.Count > 0
                ? kept[0].Point
                : Evaluate(start + sweep * sample.T);
            if (kept.Count == 0)
            {
                kept.Add((point, sample.Priority));
                continue;
            }
            var previous = kept[^1];
            if (sample.Priority < 2 && DistanceXySq(previous.Point, point) < minSpacingSq)
            {
                if (sample.Priority > previous.Priority)
                    kept[^1] = (point, sample.Priority);
                continue;
            }
            kept.Add((point, sample.Priority));
        }
        while (kept.Count > (fullCircle ? 4 : 2) &&
               kept[^2].Priority < 2 &&
               DistanceXySq(kept[^2].Point, kept[^1].Point) < minSpacingSq)
        {
            kept.RemoveAt(kept.Count - 2);
        }
        var result = new List<CadVector>(kept.Count);
        for (var i = 0; i < kept.Count; i++) result.Add(kept[i].Point);
        if (fullCircle && result.Count > 1) result[^1] = result[0];
        return result;
    }

    private List<CadVector> PolylinePoints((CadVector Point, double Bulge)[] vertices, bool closed, CadTransform transform, string type, ref bool recordedDegenerate)
    {
        if (vertices.Length == 0) return [];
        if (vertices.Length == 1)
        {
            var single = transform.Point(vertices[0].Point);
            ValidateBounds([single]);
            return [single];
        }
        ValidateBounds(vertices.Select(v => transform.Point(v.Point)));
        var result = new List<CadVector> { transform.Point(vertices[0].Point) };
        var segmentCount = closed ? vertices.Length : vertices.Length - 1;
        for (var i = 0; i < segmentCount; i++)
        {
            var (a, bulge) = vertices[i]; var b = vertices[(i + 1) % vertices.Length].Point;
            if (!double.IsFinite(bulge)) throw new CadImportException("Invalid POLYLINE bulge.");
            if (Math.Abs(bulge) < 1e-15) result.Add(transform.Point(b));
            else
            {
                var chord = b - a; var length = Math.Sqrt(chord.X * chord.X + chord.Y * chord.Y);
                if (length <= 1e-12)
                {
                    RecordDegenerateSkipped(type);
                    recordedDegenerate = true;
                    result.Add(transform.Point(b));
                    continue;
                }
                var center = (a + b) * .5 + new CadVector(-chord.Y, chord.X, 0) * ((1 - bulge * bulge) / (4 * bulge));
                var radius = length * (1 + bulge * bulge) / (4 * Math.Abs(bulge));
                var start = Math.Atan2(a.Y - center.Y, a.X - center.X);
                var arc = ParametricArc(transform.Point(center), transform.Vector(new(radius, 0, 0)), transform.Vector(new(0, radius, 0)), start, 4 * Math.Atan(bulge));
                CheckPendingVertices(result.Count + arc.Count - 1);
                result.AddRange(arc.Skip(1)); result[^1] = transform.Point(b);
            }
            CheckPendingVertices(result.Count);
        }
        return result;
    }

    private readonly record struct Homogeneous(CadVector A, double W)
    {
        public static Homogeneous operator +(Homogeneous a, Homogeneous b) => new(a.A + b.A, a.W + b.W);
        public static Homogeneous operator -(Homogeneous a, Homogeneous b) => new(a.A - b.A, a.W - b.W);
        public static Homogeneous operator *(Homogeneous a, double s) => new(a.A * s, a.W * s);
    }

    private List<CadVector> SplinePoints(Spline spline, CadTransform transform)
    {
        if (spline.ControlPoints.Count == 0 && spline.FitPoints.Count > 0)
        {
            var interpolated = InterpolateFitSpline(spline, transform);
            if (interpolated is null) return [];
            spline = interpolated;
        }
        if (spline.Knots.Count == 0 && spline.Degree >= 1 && spline.Degree <= 32 && spline.ControlPoints.Count > spline.Degree)
        {
            CheckControlCount(spline.ControlPoints.Count);
            spline = (Spline)spline.Clone();
            var intervals = spline.ControlPoints.Count - spline.Degree;
            spline.Knots.AddRange(Enumerable.Repeat(0.0, spline.Degree + 1));
            for (var i = 1; i < intervals; i++) spline.Knots.Add((double)i / intervals);
            spline.Knots.AddRange(Enumerable.Repeat(1.0, spline.Degree + 1));
        }
        var count = spline.ControlPoints.Count; var degree = spline.Degree; var knots = spline.Knots;
        CheckControlCount(count);
        if (degree < 1 || degree > 32 || count <= degree || knots.Count != count + degree + 1)
            throw new CadImportException("SPLINE has invalid degree, knots, or control points.");
        if (knots.Any(v => !double.IsFinite(v)) || knots.Zip(knots.Skip(1)).Any(p => p.First > p.Second))
            throw new CadImportException("SPLINE knots are invalid.");
        if (spline.Weights.Count != 0 && spline.Weights.Count != count) throw new CadImportException("SPLINE weight count is invalid.");
        var weights = Enumerable.Range(0, count).Select(i => spline.Weights.Count == 0 ? 1.0 : spline.Weights[i]).ToArray();
        if (weights.Any(w => !double.IsFinite(w) || w <= 0)) throw new CadImportException("SPLINE requires finite positive rational weights.");
        var controls = spline.ControlPoints.Select(p => transform.Point(CadVector.From(p))).ToArray();
        ValidateBounds(controls);
        var result = new List<CadVector>();
        for (var span = degree; span < count; span++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var left = knots[span]; var right = knots[span + 1]; if (right <= left) continue;
            var origin = controls[span - degree];
            var h = Enumerable.Range(span - degree, degree + 1).Select(i => new Homogeneous((controls[i] - origin) * weights[i], weights[i])).ToArray();
            var d1 = new Homogeneous[degree];
            for (var j = 0; j < degree; j++)
            {
                var i = span - degree + j; var denominator = knots[i + degree + 1] - knots[i + 1];
                d1[j] = denominator > 0 ? (h[j + 1] - h[j]) * (degree / denominator) : default;
            }
            var d2 = new Homogeneous[Math.Max(0, degree - 1)];
            for (var j = 0; j < degree - 1; j++)
            {
                var i = span - degree + j; var denominator = knots[i + degree + 1] - knots[i + 2];
                d2[j] = denominator > 0 ? (d1[j + 1] - d1[j]) * ((degree - 1) / denominator) : default;
            }
            var wmin = h.Min(p => p.W); var a0 = h.Max(p => p.A.Length);
            var a1 = d1.Max(p => p.A.Length); var w1 = d1.Max(p => Math.Abs(p.W));
            var a2 = d2.Length == 0 ? 0 : d2.Max(p => p.A.Length); var w2 = d2.Length == 0 ? 0 : d2.Max(p => Math.Abs(p.W));
            // Convex-hull derivative bound: chord error <= max|C''| * dt² / 8.
            // This cannot miss a narrow loop between samples, unlike midpoint-only flattening.
            var secondDerivativeBound = a2 / wmin + a0 * w2 / (wmin * wmin) +
                2 * a1 * w1 / (wmin * wmin) + 2 * a0 * w1 * w1 / (wmin * wmin * wmin);
            var required = Math.Ceiling((right - left) * Math.Sqrt(secondDerivativeBound / (8 * CurveTolerance)));
            if (!double.IsFinite(required) || required > options.Limits.MaxEntityVertices)
                ThrowResourceLimit("SPLINE exceeds the adaptive flattened vertices resource limit.");
            var segments = Math.Max(1, (int)required);
            CheckPendingVertices(result.Count + segments + 1);
            for (var step = 0; step <= segments; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var t = left + (right - left) * step / segments;
                var work = (Homogeneous[])h.Clone();
                for (var r = 1; r <= degree; r++)
                for (var j = degree; j >= r; j--)
                {
                    var i = span - degree + j;
                    var denominator = knots[i + degree - r + 1] - knots[i];
                    var alpha = denominator == 0 ? 0 : (t - knots[i]) / denominator;
                    work[j] = work[j - 1] * (1 - alpha) + work[j] * alpha;
                }
                var value = work[degree];
                if (!(value.W > 0)) throw new CadImportException("SPLINE evaluation produced an invalid weight.");
                var point = value.A * (1 / value.W) + origin;
                if (step == 0 && result.Count > 0)
                {
                    if ((point - result[^1]).Length > CurveTolerance)
                        throw new CadImportException("SPLINE has a discontinuous knot span; joining it would invent a machining segment.");
                    continue;
                }
                result.Add(point);
            }
        }
        return result;
    }

    private Spline? InterpolateFitSpline(Spline source, CadTransform transform)
    {
        var rawPoints = source.FitPoints.Select(CadVector.From).ToArray();
        if (rawPoints.Length == 0) return null;
        ValidateBounds(rawPoints.Select(transform.Point));

        var deduped = new List<CadVector>(rawPoints.Length);
        var collapsed = 0;
        foreach (var p in rawPoints)
        {
            if (deduped.Count > 0 && (p - deduped[^1]).Length <= 1e-12)
            {
                collapsed++;
                continue;
            }
            deduped.Add(p);
        }
        if (collapsed > 0) splineFitDeduplicatedCount += collapsed;

        if (source.IsClosed)
            return InterpolateClosedFitSpline(source, deduped);

        var count = deduped.Count;
        if (count < 2) return null;
        var points = deduped;
        if ((long)(count - 1) * 3 + 1 > options.Limits.MaxEntityVertices)
            ThrowResourceLimit("Fit-point SPLINE exceeds the control vertex resource limit.");
        var widths = new double[count - 1]; var total = 0.0;
        for (var i = 0; i < widths.Length; i++)
        {
            widths[i] = (points[i + 1] - points[i]).Length;
            if (!double.IsFinite(widths[i]) || widths[i] <= 1e-12)
                throw new CadImportException("SPLINE has coincident or invalid consecutive fit points.");
            total += widths[i];
        }
        for (var i = 0; i < widths.Length; i++) widths[i] /= total;
        var lower = new double[count]; var diagonal = new double[count]; var upper = new double[count];
        var right = new CadVector[count];
        // Fit-only DXF splines use chord-length parameterization and a cubic interpolant.
        // When both endpoint tangent directions exist, constrain them using the
        // total-chord-length magnitude rule.
        var start = CadVector.From(source.StartTangent); var end = CadVector.From(source.EndTangent);
        if (new[] { start.X, start.Y, start.Z, end.X, end.Y, end.Z }.Any(v => !double.IsFinite(v)))
            throw new CadImportException("SPLINE endpoint tangent is invalid.");
        var constrained = start.Length > 1e-12 && end.Length > 1e-12;
        if (constrained)
        {
            start = start.Normalized() * total; end = end.Normalized() * total;
            diagonal[0] = 2 * widths[0]; upper[0] = widths[0];
            right[0] = ((points[1] - points[0]) * (1 / widths[0]) - start) * 6;
            lower[^1] = widths[^1]; diagonal[^1] = 2 * widths[^1];
            right[^1] = (end - (points[^1] - points[^2]) * (1 / widths[^1])) * 6;
        }
        else { diagonal[0] = 1; diagonal[^1] = 1; }
        for (var i = 1; i < count - 1; i++)
        {
            lower[i] = widths[i - 1]; diagonal[i] = 2 * (widths[i - 1] + widths[i]); upper[i] = widths[i];
            right[i] = ((points[i + 1] - points[i]) * (1 / widths[i]) - (points[i] - points[i - 1]) * (1 / widths[i - 1])) * 6;
        }
        // Thomas solve: linear time and memory, unlike a dense global interpolation matrix.
        for (var i = 1; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ratio = lower[i] / diagonal[i - 1]; diagonal[i] -= ratio * upper[i - 1]; right[i] -= right[i - 1] * ratio;
            if (!(diagonal[i] > 0) || !double.IsFinite(diagonal[i])) throw new CadImportException("Fit-point SPLINE interpolation is singular.");
        }
        var second = new CadVector[count]; second[^1] = right[^1] * (1 / diagonal[^1]);
        for (var i = count - 2; i >= 0; i--) second[i] = (right[i] - second[i + 1] * upper[i]) * (1 / diagonal[i]);
        var result = new Spline { Degree = 3, Flags = source.Flags & ~SplineFlags.Rational };
        static XYZ ToXyz(CadVector p) => new(p.X, p.Y, p.Z);
        result.ControlPoints.Add(ToXyz(points[0])); result.Knots.AddRange(new double[] { 0, 0, 0, 0 });
        var parameter = 0.0;
        for (var i = 0; i < count - 1; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var h = widths[i]; var chordDerivative = (points[i + 1] - points[i]) * (1 / h);
            var initialDerivative = chordDerivative - (second[i] * 2 + second[i + 1]) * (h / 6);
            var finalDerivative = chordDerivative + (second[i] + second[i + 1] * 2) * (h / 6);
            result.ControlPoints.Add(ToXyz(points[i] + initialDerivative * (h / 3)));
            result.ControlPoints.Add(ToXyz(points[i + 1] - finalDerivative * (h / 3)));
            result.ControlPoints.Add(ToXyz(points[i + 1]));
            parameter += h;
            if (i < count - 2) result.Knots.AddRange(new[] { parameter, parameter, parameter });
        }
        result.Knots.AddRange(new double[] { 1, 1, 1, 1 });
        return result;
    }

    private Spline? InterpolateClosedFitSpline(Spline source, List<CadVector> dedupedPoints)
    {
        var n = dedupedPoints.Count;
        if (n > 1 && (dedupedPoints[0] - dedupedPoints[n - 1]).Length <= 1e-12) n--;
        if (n < 3) return null;
        if ((long)n * 3 + 1 > options.Limits.MaxEntityVertices)
            ThrowResourceLimit("Fit-point SPLINE exceeds the control vertex resource limit.");
        var widths = new double[n]; var total = 0.0;
        for (var i = 0; i < n; i++)
        {
            widths[i] = (dedupedPoints[(i + 1) % n] - dedupedPoints[i]).Length;
            if (!double.IsFinite(widths[i]) || widths[i] <= 1e-12)
                throw new CadImportException("SPLINE has coincident or invalid consecutive fit points.");
            total += widths[i];
        }
        for (var i = 0; i < n; i++) widths[i] /= total;

        // Solve the strictly diagonally dominant cyclic tridiagonal C2 system via Sherman-Morrison.
        var lower = new double[n]; var diagonal = new double[n]; var upper = new double[n];
        var rhs = new CadVector[n];
        for (var i = 0; i < n; i++)
        {
            var prev = (i - 1 + n) % n;
            var next = (i + 1) % n;
            lower[i] = widths[prev];
            diagonal[i] = 2 * (widths[prev] + widths[i]);
            upper[i] = widths[i];
            rhs[i] = ((dedupedPoints[next] - dedupedPoints[i]) * (1 / widths[i]) -
                (dedupedPoints[i] - dedupedPoints[prev]) * (1 / widths[prev])) * 6;
        }
        var alpha = lower[0];
        var beta = upper[n - 1];
        var gamma = -diagonal[0];
        var diagMod = (double[])diagonal.Clone();
        diagMod[0] -= gamma;
        diagMod[n - 1] -= alpha * beta / gamma;
        var u = new double[n]; u[0] = gamma; u[n - 1] = beta;
        var y = (CadVector[])rhs.Clone();
        var z = (double[])u.Clone();
        for (var i = 1; i < n; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ratio = lower[i] / diagMod[i - 1];
            diagMod[i] -= ratio * upper[i - 1];
            y[i] -= y[i - 1] * ratio;
            z[i] -= z[i - 1] * ratio;
            if (!(diagMod[i] > 0) || !double.IsFinite(diagMod[i]))
                throw new CadImportException("Fit-point SPLINE interpolation is singular.");
        }
        var solY = new CadVector[n];
        var solZ = new double[n];
        solY[n - 1] = y[n - 1] * (1 / diagMod[n - 1]);
        solZ[n - 1] = z[n - 1] / diagMod[n - 1];
        for (var i = n - 2; i >= 0; i--)
        {
            solY[i] = (y[i] - solY[i + 1] * upper[i]) * (1 / diagMod[i]);
            solZ[i] = (z[i] - upper[i] * solZ[i + 1]) / diagMod[i];
        }
        var vLast = alpha / gamma;
        var denom = 1.0 + solZ[0] + vLast * solZ[n - 1];
        if (Math.Abs(denom) <= 1e-15 || !double.IsFinite(denom))
            throw new CadImportException("Fit-point SPLINE interpolation is singular.");
        var dotVY = solY[0] + solY[n - 1] * vLast;
        var second = new CadVector[n];
        for (var i = 0; i < n; i++) second[i] = solY[i] - dotVY * (solZ[i] / denom);

        var result = new Spline { Degree = 3, Flags = (source.Flags | SplineFlags.Closed) & ~SplineFlags.Rational };
        static XYZ ToXyz(CadVector p) => new(p.X, p.Y, p.Z);
        result.ControlPoints.Add(ToXyz(dedupedPoints[0]));
        result.Knots.AddRange(new double[] { 0, 0, 0, 0 });
        var parameter = 0.0;
        for (var i = 0; i < n; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = (i + 1) % n;
            var h = widths[i];
            var chordDerivative = (dedupedPoints[next] - dedupedPoints[i]) * (1 / h);
            var initialDerivative = chordDerivative - (second[i] * 2 + second[next]) * (h / 6);
            var finalDerivative = chordDerivative + (second[i] + second[next] * 2) * (h / 6);
            result.ControlPoints.Add(ToXyz(dedupedPoints[i] + initialDerivative * (h / 3)));
            result.ControlPoints.Add(ToXyz(dedupedPoints[next] - finalDerivative * (h / 3)));
            result.ControlPoints.Add(ToXyz(dedupedPoints[next]));
            parameter += h;
            if (i < n - 1) result.Knots.AddRange(new[] { parameter, parameter, parameter });
        }
        result.Knots.AddRange(new double[] { 1, 1, 1, 1 });
        return result;
    }
}
