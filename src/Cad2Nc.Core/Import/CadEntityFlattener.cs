using System.Globalization;
using ACadSharp.Entities;
using ACadSharp.Tables;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Valid;

namespace Cad2Nc.Core;

/// <summary>
/// Interprets source primitives without ACadSharp's Explode/PolygonalVertexes helpers.
/// Tolerances are evaluated after every block/OCS/unit transform, in millimetres.
/// </summary>
internal sealed class CadEntityFlattener
{
    private const string ResourceLimitKey = "Cad2Nc.ResourceLimit";
    private readonly ImportOptions options;
    private readonly CancellationToken cancellationToken;
    private readonly GeometryFactory factory = new();
    private readonly CurveTessellator curveTessellator;
    private readonly SplineInterpolator splineInterpolator;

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

    internal ImportOptions Options => options;
    internal CancellationToken CancellationToken => cancellationToken;
    internal double ZTolerance => Math.Max(1e-6, Math.Max(options.FlatteningTolerance, options.SnapTolerance));
    internal double CurveTolerance => Math.Min(options.FlatteningTolerance, GeometryTolerances.CurvePrecisionCap);

    public IReadOnlyDictionary<string, int> Ignored => ignored;
    public IReadOnlyList<Diagnostic> Diagnostics => diagnostics;
    public double Elevation => double.IsFinite(minZ) ? (minZ + maxZ) * .5 : 0;

    private sealed record SelfIntersectionAggregate(string FirstType, ulong FirstHandle, double FirstX, double FirstY, int Count);
    private sealed record InvalidEntityAggregate(ulong FirstHandle, string FirstReason, int Count);

    public CadEntityFlattener(ImportOptions options, CancellationToken cancellationToken = default)
    {
        this.options = options;
        this.cancellationToken = cancellationToken;
        curveTessellator = new CurveTessellator(this);
        splineInterpolator = new SplineInterpolator(this);
    }

    public List<CadLineRecord> Flatten(ACadSharp.CadDocument document, double scale)
    {
        ArgumentNullException.ThrowIfNull(document);
        ResetState();
        var transform = CadTransform.Scale(scale, scale, scale);
        var blocks = new HashSet<BlockRecord>(ReferenceEqualityComparer.Instance);
        var defaultLayer = document.Layers.FirstOrDefault(l => l.Name == "0");
        foreach (var entity in document.Entities) Expand(entity, transform, "0", defaultLayer, blocks, 0);
        if (double.IsFinite(minZ) && double.IsFinite(maxZ) && maxZ - minZ > ZTolerance && !options.TolerantRecovery)
            throw new CadImportException("Machining entities lie on multiple Z planes; partial NC output is not allowed.");
        FlushDiagnostics();
        return new List<CadLineRecord>(lines);
    }

    private void ResetState()
    {
        lines.Clear();
        diagnostics.Clear();
        ignored.Clear();
        degenerateSkippedByType.Clear();
        proxySkipped.Clear();
        unresolvedXrefNames.Clear();
        selfIntersectingByLayer.Clear();
        invalidEntitiesByLayerType.Clear();
        visitedEntities = 0;
        vertexCount = 0;
        closedCount = 0;
        unresolvedXrefCount = 0;
        splineFitDeduplicatedCount = 0;
        backtrackCleanedCount = 0;
        minZ = double.PositiveInfinity;
        maxZ = double.NegativeInfinity;
    }

    internal static void ThrowResourceLimit(string message)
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

    internal void ExpandZRange(double lo, double hi)
    {
        minZ = Math.Min(minZ, lo);
        maxZ = Math.Max(maxZ, hi);
    }

    internal void RecordDegenerateSkipped(string type)
    {
        var key = string.IsNullOrWhiteSpace(type) ? "ENTITY" : type;
        degenerateSkippedByType[key] = degenerateSkippedByType.GetValueOrDefault(key) + 1;
    }

    internal void RecordSplineFitDeduplicated(int count) => splineFitDeduplicatedCount += count;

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
                points = curveTessellator.CirclePoints(arc, transform, arc.StartAngle, CurveTessellator.PositiveSweep(arc.StartAngle, arc.EndAngle));
                break;
            case Circle circle:
                points = curveTessellator.CirclePoints(circle, transform, 0, Math.Tau);
                closed = true;
                break;
            case Ellipse ellipse:
                var major = CadVector.From(ellipse.MajorAxisEndPoint);
                var minor = CadVector.Cross(CadVector.From(ellipse.Normal).Normalized(), major) * ellipse.RadiusRatio;
                if (!(major.Length > 0) || !(ellipse.RadiusRatio > 0) || !double.IsFinite(ellipse.RadiusRatio))
                    throw new CadImportException($"Invalid ELLIPSE {entity.Handle:X}.");
                closed = ellipse.IsFullEllipse;
                points = curveTessellator.ParametricArc(
                    transform.Point(CadVector.From(ellipse.Center)),
                    transform.Vector(major),
                    transform.Vector(minor),
                    ellipse.StartParameter,
                    closed ? Math.Tau : CurveTessellator.PositiveSweep(ellipse.StartParameter, ellipse.EndParameter));
                break;
            case LwPolyline polyline:
                CheckControlCount(polyline.Vertices.Count);
                closed = polyline.IsClosed;
                points = curveTessellator.PolylinePoints(
                    polyline.Vertices.Select(v => (new CadVector(v.Location.X, v.Location.Y, polyline.Elevation), v.Bulge)).ToArray(),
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
                points = curveTessellator.PolylinePoints(vertices2d, closed, transform.Then(CadTransform.Ocs(polyline.Normal)), entity.ObjectName, ref recordedDegenerate);
                break;
            case Polyline3D polyline:
                CheckControlCount(polyline.Vertices.Count);
                closed = polyline.IsClosed;
                points = polyline.Vertices.Select(v => transform.Point(CadVector.From(v.Location))).ToList();
                break;
            case Spline spline:
                points = splineInterpolator.SplinePoints(spline, transform);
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

    internal void CheckControlCount(int count)
    {
        if (count > options.Limits.MaxEntityVertices)
            ThrowResourceLimit("CAD entity exceeds the control vertex resource limit.");
    }

    private static bool WithinBacktrackTolerance(Coordinate a, Coordinate b) =>
        GeometryMath.DistanceSquared(a, b) <= GeometryTolerances.BacktrackToleranceSquared;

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
        var zlo = points.Min(p => p.Z);
        var zhi = points.Max(p => p.Z);
        if (zhi - zlo > ZTolerance && !options.TolerantRecovery)
            throw new CadImportException($"Non-planar {type} {handle:X} cannot be projected to XY.");
        var coordinates = new List<Coordinate>(points.Count + 1);
        foreach (var p in points)
        {
            if (coordinates.Count == 0 || Math.Abs(coordinates[^1].X - p.X) > 1e-10 || Math.Abs(coordinates[^1].Y - p.Y) > 1e-10)
                coordinates.Add(new Coordinate(p.X, p.Y));
        }
        if (closed && coordinates.Count > 2 && !coordinates[0].Equals2D(coordinates[^1]))
            coordinates.Add(coordinates[0].Copy());
        if (options.TolerantRecovery && coordinates.Count >= 3)
            coordinates = CleanBacktracks(coordinates);
        if (coordinates.Count < 2)
        {
            if (!recordedDegenerate) RecordDegenerateSkipped(type);
            return;
        }
        ExpandZRange(zlo, zhi);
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

    internal void CheckPendingVertices(int count)
    {
        if (count > options.Limits.MaxEntityVertices || (long)vertexCount + count > options.Limits.MaxDocumentVertices)
            ThrowResourceLimit("Drawing exceeds the flattened vertices resource limit.");
    }

    internal void ValidateBounds(IEnumerable<CadVector> points)
    {
        var loX = double.PositiveInfinity;
        var loY = double.PositiveInfinity;
        var hiX = double.NegativeInfinity;
        var hiY = double.NegativeInfinity;
        foreach (var p in points)
        {
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z) ||
                Math.Max(Math.Abs(p.X), Math.Max(Math.Abs(p.Y), Math.Abs(p.Z))) > options.Limits.MaxAbsoluteCoordinate)
                throw new CadImportException("Entity exceeds supported CAD physical bounds.");
            loX = Math.Min(loX, p.X);
            hiX = Math.Max(hiX, p.X);
            loY = Math.Min(loY, p.Y);
            hiY = Math.Max(hiY, p.Y);
        }
        if (hiX - loX > options.Limits.MaxSpan || hiY - loY > options.Limits.MaxSpan)
            throw new CadImportException("Entity exceeds supported CAD physical bounds.");
    }
}
