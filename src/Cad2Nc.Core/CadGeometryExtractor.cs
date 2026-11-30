using System.Collections.Immutable;
using System.Globalization;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Overlay.Snap;
using NetTopologySuite.Operation.Polygonize;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Precision;

namespace Cad2Nc.Core;

public sealed record ImportLimits
{
    public long MaxDwgFileBytes { get; init; } = 128L * 1024 * 1024;
    public long MaxDxfFileBytes { get; init; } = 256L * 1024 * 1024;
    public int MaxEntityVertices { get; init; } = 250_000;
    public int MaxDocumentVertices { get; init; } = 2_000_000;
    public int MaxMachiningEntities { get; init; } = 50_000;
    public int MaxClosedContours { get; init; } = 2_500;
    public int MaxInsertDepth { get; init; } = 64;
    public long MaxTopologyCandidates { get; init; } = 2_000_000;
    public long MaxTopologyQueryResults { get; init; } = 4_000_000;
    public int MaxDiagnosticBytes { get; init; } = 4 * 1024 * 1024;
    public double MaxSpan { get; init; } = 1_000_000;
    public double MaxAbsoluteCoordinate { get; init; } = 10_000_000_000;
}

public sealed record ImportOptions
{
    public double FlatteningTolerance { get; init; } = 0.05;
    public double SnapTolerance { get; init; } = 0.01;
    public bool TolerantRecovery { get; init; } = false;
    public ImportLimits Limits { get; init; } = new();
    public static ImportOptions Interactive() => new() { TolerantRecovery = true };
    internal void Validate()
    {
        if (!double.IsFinite(FlatteningTolerance) || FlatteningTolerance <= 0 || !double.IsFinite(SnapTolerance) || SnapTolerance < 0)
            throw new ArgumentOutOfRangeException(nameof(FlatteningTolerance), "Import tolerances must be finite and positive (snap may be zero).");
        if (Limits is null || Limits.MaxEntityVertices < 2 || Limits.MaxDocumentVertices < 2 || Limits.MaxMachiningEntities < 1 ||
            Limits.MaxClosedContours < 1 || Limits.MaxInsertDepth < 1 || Limits.MaxDwgFileBytes < 1 || Limits.MaxDxfFileBytes < 1 ||
            Limits.MaxTopologyCandidates < 1 || Limits.MaxTopologyQueryResults < 1 || Limits.MaxDiagnosticBytes < 1 ||
            !double.IsFinite(Limits.MaxSpan) || Limits.MaxSpan <= 0 || !double.IsFinite(Limits.MaxAbsoluteCoordinate) || Limits.MaxAbsoluteCoordinate <= 0)
            throw new ArgumentOutOfRangeException(nameof(Limits));
    }
}

/// <summary>Deterministic, millimetre-based conversion of CAD primitives to independent closed boundaries.</summary>
public sealed class CadGeometryExtractor
{
    private readonly ImportOptions options;
    private readonly GeometryFactory factory = new();
    public CadGeometryExtractor(ImportOptions? options = null)
    {
        this.options = options ?? new(); this.options.Validate();
    }

    public CadImportResult Extract(ACadSharp.CadDocument drawing, string sourcePath = "", string sourceHash = "",
        IEnumerable<Diagnostic>? diagnostics = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(drawing);
        cancellationToken.ThrowIfCancellationRequested();
        var messages = (diagnostics ?? []).ToList();
        var unitCode = (int)drawing.Header.InsUnits;
        var scale = MillimetreScale(unitCode);
        if (unitCode == 0) messages.Add(new("units.unspecified", "图纸未声明单位，请确认按毫米解释。", DiagnosticSeverity.Warning));
        else if (Math.Abs(scale - 1) > 1e-12) messages.Add(new("units.converted", $"图纸坐标已按 {scale:G12} 倍换算为毫米。", DiagnosticSeverity.Information));
        var flattener = new CadEntityFlattener(options, cancellationToken);
        var lines = flattener.Flatten(drawing, scale);
        messages.AddRange(flattener.Diagnostics);
        if (Math.Abs(flattener.Elevation) > Math.Max(options.FlatteningTolerance, options.SnapTolerance) &&
            !flattener.Diagnostics.Any(d => d.Code == "geometry.multi_z_projected"))
            messages.Add(new("geometry.elevation", "同一非零标高的平面图形已投影到 XY；NC 的 Z 由加工深度控制。", RequiresConfirmation: true));
        if (flattener.Ignored.Count > 0)
            messages.Add(new("geometry.ignored", "已忽略非加工实体：" + string.Join("，", flattener.Ignored.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} × {p.Value}")),
                RequiresConfirmation: true, Count: flattener.Ignored.Values.Sum()));
        var polygons = Polygonize(lines, messages, cancellationToken);
        var contours = ClassifyContours(polygons, cancellationToken);
        foreach (var contour in contours.Where(c => c.DefaultCutSide == CutSide.Inside))
            messages.Add(new("geometry.inner_hole", "已识别为零件内孔，默认设为内侧加工，可手动修改。",
                DiagnosticSeverity.Information, contour.Id));
        for (var i = 0; i < polygons.Count; i++)
            if (polygons[i].MergedCount > 0)
                messages.Add(new("geometry.duplicate_contour",
                    $"图层「{polygons[i].Layer}」已合并 {polygons[i].MergedCount} 个重复提取的轮廓，保留 {contours[i].Id}，仅加工一次。",
                    DiagnosticSeverity.Information, contours[i].Id, Count: polygons[i].MergedCount));
        if (contours.Length == 0) messages.Add(new("geometry.no_contours", "没有找到闭合加工轮廓。"));
        if (contours.Any(c => c.Layer.Contains('\ufffd')))
            messages.Add(new("layers.encoding", "部分图层名称无法正确解码。", RequiresConfirmation: true));
        return new(new(sourcePath, sourceHash, contours, messages.ToImmutableArray(), unitCode == 0));
    }

    internal sealed record RingRecord(string Layer, Polygon Polygon, string[] Types, int MergedCount = 0);

    private List<RingRecord> Polygonize(List<CadLineRecord> records, List<Diagnostic> diagnostics, CancellationToken token)
    {
        var result = new List<RingRecord>();
        var seenRings = new Dictionary<string, string>(StringComparer.Ordinal);
        var crossLayerDuplicates = new Dictionary<(string Previous, string Current), int>();
        var minimumIssueLength = Math.Max(options.SnapTolerance * .1, 1e-8);
        foreach (var layerGroup in records.GroupBy(r => r.Layer).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var layer = layerGroup.Key; var sourceLines = layerGroup.ToArray();
            if (options.TolerantRecovery)
            {
                PolygonizeLayerTolerant(layer, sourceLines, minimumIssueLength, result, seenRings, crossLayerDuplicates, diagnostics, token);
                continue;
            }
            ValidateLineConflicts(sourceLines, minimumIssueLength, token);
            try
            {
                var inputGeometries = options.SnapTolerance > 0
                    ? SnapNearbyEndpoints(sourceLines, options.SnapTolerance, token)
                    : sourceLines.Select(r => (Geometry)r.Line).ToArray();
                var noded = UnaryUnionOp.Union(inputGeometries);
                if (options.SnapTolerance > 0)
                    noded = UnaryUnionOp.Union(GeometrySnapper.SnapToSelf(noded, options.SnapTolerance, false));
                var branchSpurTolerance = Math.Max(options.SnapTolerance, minimumIssueLength);
                if (CountBranches(noded, branchSpurTolerance, token, out _) is var branches && branches > 0)
                    throw new CadImportException($"Machining layer '{layer}' contains {branches} crossing or branching node(s); polygonization would invent cut boundaries.");
                var polygonizer = new Polygonizer(); polygonizer.Add(noded);
                var faces = polygonizer.GetPolygons();
                var issues = polygonizer.GetDangles().Count(g => g.Length > minimumIssueLength) +
                    polygonizer.GetCutEdges().Count(g => g.Length > minimumIssueLength) +
                    polygonizer.GetInvalidRingLines().Count(g => g.Length > minimumIssueLength);
                if (issues > 0)
                    diagnostics.Add(new("geometry.open_linework", $"图层「{layer}」有 {issues} 段 open or invalid linework，未生成轮廓。", RequiresConfirmation: true, Count: issues));
                var types = sourceLines.Select(r => r.EntityType).Distinct().Order(StringComparer.Ordinal).ToArray();
                foreach (var face in faces.Cast<Polygon>())
                {
                    AddRing((LinearRing)face.ExteriorRing);
                    for (var hole = 0; hole < face.NumInteriorRings; hole++) AddRing((LinearRing)face.GetInteriorRingN(hole));
                }
                void AddRing(LinearRing ring)
                {
                    token.ThrowIfCancellationRequested();
                    var polygon = factory.CreatePolygon((LinearRing)ring.Copy());
                    if (!polygon.IsValid) throw new CadImportException($"Layer '{layer}' generated an invalid ring; partial NC output is not allowed.");
                    if (polygon.Area <= Math.Max(options.SnapTolerance * options.SnapTolerance, 1e-10)) return;
                    var normalized = (Polygon)polygon.Copy(); normalized.Normalize();
                    var key = Convert.ToHexString(normalized.AsBinary());
                    if (seenRings.TryGetValue(key, out var previousLayer))
                    {
                        if (previousLayer == layer) return;
                        throw new CadImportException($"Identical closed machining contours on layers '{previousLayer}' and '{layer}'; duplicate cutting is not allowed.");
                    }
                    if (result.Count >= options.Limits.MaxClosedContours) throw new CadImportException("Drawing exceeds the closed contours resource limit.");
                    seenRings.Add(key, layer);
                    if (!Orientation.IsCCW(polygon.ExteriorRing.Coordinates)) polygon = (Polygon)polygon.Reverse();
                    result.Add(new(layer, polygon, types));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (CadImportException) { throw; }
            catch (Exception ex) { throw new CadImportException($"Layer '{layer}' could not be processed completely; stopped to prevent partial NC output.", ex); }
        }
        var merged = MergeDuplicateRings(result.OrderBy(r => r.Layer, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Layer, StringComparer.Ordinal)
            .ThenByDescending(r => r.Polygon.Area).ThenBy(r => r.Polygon.EnvelopeInternal.MinX).ThenBy(r => r.Polygon.EnvelopeInternal.MinY)
            .ThenBy(r => r.Polygon.EnvelopeInternal.MaxX).ThenBy(r => r.Polygon.EnvelopeInternal.MaxY).ToList(), token, crossLayerDuplicates);
        foreach (var ((previousLayer, layer), count) in crossLayerDuplicates
            .OrderBy(p => p.Key.Current, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key.Current, StringComparer.Ordinal)
            .ThenBy(p => p.Key.Previous, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key.Previous, StringComparer.Ordinal))
        {
            diagnostics.Add(new("geometry.cross_layer_duplicate",
                $"图层「{layer}」与「{previousLayer}」存在完全重合的重复轮廓，已自动去重保留「{previousLayer}」的轮廓，请确认图层。",
                DiagnosticSeverity.Warning, RequiresConfirmation: true, Count: count));
        }
        return merged;
    }

    private void PolygonizeLayerTolerant(
        string layer,
        CadLineRecord[] sourceLines,
        double minimumIssueLength,
        List<RingRecord> result,
        Dictionary<string, string> seenRings,
        Dictionary<(string Previous, string Current), int> crossLayerDuplicates,
        List<Diagnostic> diagnostics,
        CancellationToken token)
    {
        var components = PartitionConnectedComponents(sourceLines, options.SnapTolerance, token);
        var dupTol = Math.Max(options.SnapTolerance, minimumIssueLength);
        var branchSpurTolerance = Math.Max(options.SnapTolerance, minimumIssueLength);
        var minimumArea = Math.Max(options.SnapTolerance * options.SnapTolerance, 1e-10);

        var layerDuplicateEdges = 0;
        var layerOpenIssues = 0;
        var layerIsolatedConflicts = 0;
        (double X, double Y)? firstConflictPoint = null;

        void RecordConflict(Coordinate? coord, CadLineRecord[] component)
        {
            layerIsolatedConflicts++;
            if (firstConflictPoint is not null) return;
            var fallback = coord ?? ComponentCenter(component);
            firstConflictPoint = (fallback.X, fallback.Y);
        }

        foreach (var component in components)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var deduped = DeduplicateCoveredEdges(component, minimumIssueLength, dupTol, token, out var droppedDuplicates);
                layerDuplicateEdges += droppedDuplicates;
                if (deduped.Length == 0) continue;

                if (TryFindLineConflict(deduped, minimumIssueLength, token, out var conflictPoint))
                {
                    RecordConflict(conflictPoint, deduped);
                    continue;
                }

                var inputGeometries = options.SnapTolerance > 0
                    ? SnapNearbyEndpoints(deduped, options.SnapTolerance, token)
                    : deduped.Select(r => (Geometry)r.Line).ToArray();
                if (inputGeometries.Length == 0) continue;

                var noded = UnaryUnionOp.Union(inputGeometries);
                if (options.SnapTolerance > 0)
                    noded = UnaryUnionOp.Union(GeometrySnapper.SnapToSelf(noded, options.SnapTolerance, false));

                if (CountBranches(noded, branchSpurTolerance, token, out var firstBranch) > 0)
                {
                    RecordConflict(firstBranch, deduped);
                    continue;
                }

                var polygonizer = new Polygonizer();
                polygonizer.Add(noded);
                var faces = polygonizer.GetPolygons();

                var componentRings = new List<Polygon>();
                var componentInvalid = false;
                Coordinate? invalidCenter = null;
                foreach (var face in faces.Cast<Polygon>())
                {
                    if (!CollectValidRing((LinearRing)face.ExteriorRing))
                    {
                        componentInvalid = true;
                        break;
                    }
                    for (var hole = 0; hole < face.NumInteriorRings; hole++)
                    {
                        if (!CollectValidRing((LinearRing)face.GetInteriorRingN(hole)))
                        {
                            componentInvalid = true;
                            break;
                        }
                    }
                    if (componentInvalid) break;
                }

                bool CollectValidRing(LinearRing ring)
                {
                    token.ThrowIfCancellationRequested();
                    var polygon = factory.CreatePolygon((LinearRing)ring.Copy());
                    if (!polygon.IsValid)
                    {
                        invalidCenter = polygon.EnvelopeInternal.Centre;
                        return false;
                    }
                    if (polygon.Area > minimumArea) componentRings.Add(polygon);
                    return true;
                }

                if (componentInvalid)
                {
                    RecordConflict(invalidCenter, deduped);
                    continue;
                }

                layerOpenIssues += polygonizer.GetDangles().Count(g => g.Length > minimumIssueLength) +
                    polygonizer.GetCutEdges().Count(g => g.Length > minimumIssueLength) +
                    polygonizer.GetInvalidRingLines().Count(g => g.Length > minimumIssueLength);

                var types = deduped.Select(r => r.EntityType).Distinct().Order(StringComparer.Ordinal).ToArray();
                foreach (var polygon in componentRings)
                {
                    token.ThrowIfCancellationRequested();
                    var normalized = (Polygon)polygon.Copy();
                    normalized.Normalize();
                    var key = Convert.ToHexString(normalized.AsBinary());
                    if (seenRings.TryGetValue(key, out var previousLayer))
                    {
                        if (previousLayer == layer) continue;
                        var pair = (previousLayer, layer);
                        crossLayerDuplicates[pair] = crossLayerDuplicates.GetValueOrDefault(pair) + 1;
                        continue;
                    }
                    if (result.Count >= options.Limits.MaxClosedContours)
                        throw new CadImportException("Drawing exceeds the closed contours resource limit.");
                    seenRings.Add(key, layer);
                    var oriented = Orientation.IsCCW(polygon.ExteriorRing.Coordinates)
                        ? polygon
                        : (Polygon)polygon.Reverse();
                    result.Add(new(layer, oriented, types));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (CadImportException) { throw; }
            catch (Exception)
            {
                RecordConflict(null, component);
            }
        }

        if (layerDuplicateEdges > 0)
            diagnostics.Add(new("geometry.duplicate_edges",
                $"图层「{layer}」已自动合并 {layerDuplicateEdges} 条重复重合线段。",
                DiagnosticSeverity.Information, Count: layerDuplicateEdges));

        if (layerIsolatedConflicts > 0)
        {
            var coord = firstConflictPoint ?? (0, 0);
            var message = layerIsolatedConflicts == 1
                ? string.Create(CultureInfo.InvariantCulture,
                    $"图层「{layer}」坐标 ({coord.X:F1}, {coord.Y:F1}) 附近存在交叉或分支线段，已隔离跳过该局部图形（其余闭合轮廓已正常提取）。")
                : string.Create(CultureInfo.InvariantCulture,
                    $"图层「{layer}」共有 {layerIsolatedConflicts} 处局部图形存在交叉或分支线段（首处位于坐标 ({coord.X:F1}, {coord.Y:F1}) 附近），已隔离跳过（其余闭合轮廓已正常提取）。");
            diagnostics.Add(new("geometry.isolated_conflict", message,
                DiagnosticSeverity.Warning, RequiresConfirmation: true, Count: layerIsolatedConflicts));
        }

        if (layerOpenIssues > 0)
            diagnostics.Add(new("geometry.open_linework",
                $"图层「{layer}」有 {layerOpenIssues} 段 open or invalid linework，未生成轮廓。",
                RequiresConfirmation: true, Count: layerOpenIssues));
    }

    private List<CadLineRecord[]> PartitionConnectedComponents(CadLineRecord[] records, double snapTolerance, CancellationToken token)
    {
        var count = records.Length;
        if (count == 0) return [];
        if (count == 1) return [records];

        var tree = new STRtree<int>();
        for (var i = 0; i < count; i++) tree.Insert(records[i].Line.EnvelopeInternal, i);
        tree.Build();

        var parent = new int[count];
        for (var i = 0; i < count; i++) parent[i] = i;
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int a, int b)
        {
            var ra = Find(a); var rb = Find(b);
            if (ra == rb) return;
            if (ra < rb) parent[rb] = ra; else parent[ra] = rb;
        }

        long candidates = 0, queryResults = 0;
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var env = new Envelope(records[i].Line.EnvelopeInternal);
            if (snapTolerance > 0) env.ExpandBy(snapTolerance);
            var hits = tree.Query(env);
            queryResults += hits.Count;
            if (queryResults > options.Limits.MaxTopologyQueryResults)
                throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var j in hits)
            {
                if (j <= i) continue;
                if (++candidates > options.Limits.MaxTopologyCandidates)
                    throw new CadImportException("Linework spatial candidates exceed the safe topology budget.");
                if (Find(i) == Find(j)) continue;
                var connected = snapTolerance > 0
                    ? records[i].Line.Distance(records[j].Line) <= snapTolerance
                    : records[i].Line.Intersects(records[j].Line);
                if (connected) Union(i, j);
            }
        }

        var groups = new Dictionary<int, List<CadLineRecord>>();
        for (var i = 0; i < count; i++)
        {
            var root = Find(i);
            if (!groups.TryGetValue(root, out var list)) groups[root] = list = [];
            list.Add(records[i]);
        }
        return groups.OrderBy(p => p.Key).Select(p => p.Value.ToArray()).ToList();
    }

    private CadLineRecord[] DeduplicateCoveredEdges(
        CadLineRecord[] component,
        double minimumIssueLength,
        double dupTol,
        CancellationToken token,
        out int duplicateCount)
    {
        duplicateCount = 0;
        if (component.Length <= 1) return component;

        var order = Enumerable.Range(0, component.Length)
            .OrderByDescending(i => component[i].Line.Length)
            .ThenBy(i => i)
            .ToArray();

        var tree = new STRtree<int>();
        for (var pos = 0; pos < order.Length; pos++)
            tree.Insert(component[order[pos]].Line.EnvelopeInternal, pos);
        tree.Build();

        var dropped = new bool[order.Length];
        long candidates = 0, queryResults = 0;
        for (var pos = 0; pos < order.Length; pos++)
        {
            token.ThrowIfCancellationRequested();
            var candLine = component[order[pos]].Line;
            var env = new Envelope(candLine.EnvelopeInternal);
            if (dupTol > 0) env.ExpandBy(dupTol);
            var hits = tree.Query(env);
            queryResults += hits.Count;
            if (queryResults > options.Limits.MaxTopologyQueryResults)
                throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var otherPos in hits)
            {
                if (otherPos >= pos || dropped[otherPos]) continue;
                if (++candidates > options.Limits.MaxTopologyCandidates)
                    throw new CadImportException("Linework spatial candidates exceed the safe topology budget.");
                var coverLine = component[order[otherPos]].Line;
                if (IsCoveredBy(candLine, coverLine, minimumIssueLength, dupTol))
                {
                    dropped[pos] = true;
                    duplicateCount++;
                    break;
                }
            }
        }

        if (duplicateCount == 0) return component;
        var keptFlags = new bool[component.Length];
        for (var pos = 0; pos < order.Length; pos++)
            if (!dropped[pos]) keptFlags[order[pos]] = true;
        var kept = new List<CadLineRecord>(component.Length - duplicateCount);
        for (var i = 0; i < component.Length; i++)
            if (keptFlags[i]) kept.Add(component[i]);
        return kept.ToArray();
    }

    private static bool IsCoveredBy(LineString candidate, LineString coverer, double minimumIssueLength, double dupTol)
    {
        var coverEnv = coverer.EnvelopeInternal;
        var candEnv = candidate.EnvelopeInternal;
        if (candEnv.MinX < coverEnv.MinX - dupTol || candEnv.MaxX > coverEnv.MaxX + dupTol ||
            candEnv.MinY < coverEnv.MinY - dupTol || candEnv.MaxY > coverEnv.MaxY + dupTol)
            return false;

        if (coverer.Intersects(candidate))
        {
            var intersection = coverer.Intersection(candidate);
            if (intersection.Length > minimumIssueLength)
            {
                var remainder = candidate.Difference(coverer);
                if (remainder.Length <= dupTol)
                    return true;
            }
        }

        // Near-coincident duplicate pair within SnapTolerance.
        if (dupTol > 0 && candidate.Length > dupTol * 4 &&
            Math.Abs(candidate.Length - coverer.Length) <= dupTol * 2 &&
            IsLineWithinDistance(candidate.Coordinates, coverer.Coordinates, dupTol) &&
            IsLineWithinDistance(coverer.Coordinates, candidate.Coordinates, dupTol))
            return true;

        // Shorter collinear duplicate shifted by sub-micron floating-point drift.
        var nearTol = Math.Min(dupTol, minimumIssueLength);
        if (nearTol > 0 && candidate.Length > nearTol * 4 &&
            candidate.Length <= coverer.Length + nearTol &&
            IsLineWithinDistance(candidate.Coordinates, coverer.Coordinates, nearTol))
            return true;

        return false;
    }

    private static bool IsLineWithinDistance(Coordinate[] source, Coordinate[] target, double tolerance)
    {
        if (source.Length < 2 || target.Length < 2) return false;
        var tolSq = tolerance * tolerance;
        STRtree<int>? segmentTree = null;
        if (target.Length > 33)
        {
            segmentTree = new STRtree<int>();
            for (var seg = 0; seg < target.Length - 1; seg++)
                segmentTree.Insert(new Envelope(target[seg], target[seg + 1]), seg);
            segmentTree.Build();
        }
        for (var i = 0; i < source.Length; i++)
        {
            var p = source[i];
            if (!IsPointWithinRing(p.X, p.Y, target, segmentTree, tolerance, tolSq)) return false;
            if (i + 1 < source.Length)
            {
                var q = source[i + 1];
                if (!IsPointWithinRing((p.X + q.X) * 0.5, (p.Y + q.Y) * 0.5, target, segmentTree, tolerance, tolSq)) return false;
            }
        }
        return true;
    }

    private static Coordinate ComponentCenter(CadLineRecord[] component)
    {
        var env = new Envelope();
        foreach (var record in component) env.ExpandToInclude(record.Line.EnvelopeInternal);
        return env.IsNull ? new Coordinate(0, 0) : env.Centre;
    }

    // Polygonizer can return the same boundary as a face shell and another face's
    // hole with different vertices or floating-point noise. Compare temporary
    // precision-reduced copies (plus a grid-free tolerance fallback across rounding
    // boundaries), never round the geometry used for machining.
    internal List<RingRecord> MergeDuplicateRings(List<RingRecord> records, CancellationToken token = default) =>
        MergeDuplicateRings(records, token, crossLayerDuplicates: null);

    private List<RingRecord> MergeDuplicateRings(
        List<RingRecord> records,
        CancellationToken token,
        Dictionary<(string Previous, string Current), int>? crossLayerDuplicates)
    {
        const double tolerance = 1e-7;
        const double cellSize = 1e-4;
        var precision = new PrecisionModel(10_000_000d);
        var buckets = new Dictionary<(long X, long Y), List<(int Index, Polygon? Reduced, Envelope Bounds)>>();
        var result = new List<RingRecord>();
        long comparisons = 0;
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            var reducedGeometry = GeometryPrecisionReducer.Reduce(record.Polygon, precision);
            var reduced = reducedGeometry is Polygon p && !p.IsEmpty && p.IsValid && p.NumInteriorRings == 0 ? p : null;
            var bounds = record.Polygon.EnvelopeInternal;
            var minXLo = (long)Math.Floor((bounds.MinX - tolerance) / cellSize);
            var minXHi = (long)Math.Floor((bounds.MinX + tolerance) / cellSize);
            var minYLo = (long)Math.Floor((bounds.MinY - tolerance) / cellSize);
            var minYHi = (long)Math.Floor((bounds.MinY + tolerance) / cellSize);
            var duplicateIndex = -1;
            for (var cx = minXLo; cx <= minXHi && duplicateIndex < 0; cx++)
            for (var cy = minYLo; cy <= minYHi && duplicateIndex < 0; cy++)
            {
                if (!buckets.TryGetValue((cx, cy), out var bucket)) continue;
                foreach (var candidate in bucket)
                {
                    token.ThrowIfCancellationRequested();
                    if (Math.Abs(bounds.MinX - candidate.Bounds.MinX) > tolerance ||
                        Math.Abs(bounds.MinY - candidate.Bounds.MinY) > tolerance ||
                        Math.Abs(bounds.MaxX - candidate.Bounds.MaxX) > tolerance ||
                        Math.Abs(bounds.MaxY - candidate.Bounds.MaxY) > tolerance)
                        continue;
                    if (++comparisons > options.Limits.MaxTopologyCandidates)
                        throw new CadImportException("Contour comparisons exceed the safe topology budget.");
                    var previous = result[candidate.Index];
                    var equivalent = (reduced is not null && candidate.Reduced is not null && reduced.EqualsTopologically(candidate.Reduced))
                        || RingsMatchWithinTolerance(record.Polygon, previous.Polygon, tolerance);
                    if (!equivalent) continue;
                    if (previous.Layer != record.Layer)
                    {
                        if (!options.TolerantRecovery)
                            throw new CadImportException($"Identical closed machining contours on layers '{previous.Layer}' and '{record.Layer}'; duplicate cutting is not allowed.");
                        if (crossLayerDuplicates is not null)
                        {
                            var pair = (previous.Layer, record.Layer);
                            crossLayerDuplicates[pair] = crossLayerDuplicates.GetValueOrDefault(pair) + 1;
                        }
                        duplicateIndex = candidate.Index;
                        break;
                    }
                    duplicateIndex = candidate.Index;
                    result[duplicateIndex] = previous with
                    {
                        MergedCount = previous.MergedCount + record.MergedCount + 1,
                        Types = previous.Types.Concat(record.Types).Distinct().Order(StringComparer.Ordinal).ToArray()
                    };
                    break;
                }
            }
            if (duplicateIndex >= 0) continue;
            var primaryCell = ((long)Math.Floor(bounds.MinX / cellSize), (long)Math.Floor(bounds.MinY / cellSize));
            if (!buckets.TryGetValue(primaryCell, out var primaryBucket)) buckets[primaryCell] = primaryBucket = [];
            primaryBucket.Add((result.Count, reduced, bounds));
            result.Add(record);
        }
        return result;
    }

    private static bool RingsMatchWithinTolerance(Polygon first, Polygon second, double tolerance)
    {
        if (Math.Abs(first.Area - second.Area) > tolerance * Math.Max(first.Length, second.Length) + 1e-12)
            return false;
        var a = first.ExteriorRing.Coordinates;
        var b = second.ExteriorRing.Coordinates;
        return AllVerticesAndMidpointsWithinDistance(a, b, tolerance) &&
            AllVerticesAndMidpointsWithinDistance(b, a, tolerance);
    }

    private static bool AllVerticesAndMidpointsWithinDistance(Coordinate[] source, Coordinate[] target, double tolerance)
    {
        if (source.Length < 4 || target.Length < 4) return false;
        var tolSq = tolerance * tolerance;
        STRtree<int>? segmentTree = null;
        if (target.Length > 33)
        {
            segmentTree = new STRtree<int>();
            for (var seg = 0; seg < target.Length - 1; seg++)
                segmentTree.Insert(new Envelope(target[seg], target[seg + 1]), seg);
            segmentTree.Build();
        }
        for (var i = 0; i < source.Length - 1; i++)
        {
            var p = source[i];
            if (!IsPointWithinRing(p.X, p.Y, target, segmentTree, tolerance, tolSq)) return false;
            var q = source[i + 1];
            if (!IsPointWithinRing((p.X + q.X) * 0.5, (p.Y + q.Y) * 0.5, target, segmentTree, tolerance, tolSq)) return false;
        }
        return true;
    }

    private static bool IsPointWithinRing(double px, double py, Coordinate[] ring, STRtree<int>? segmentTree, double tolerance, double tolSq)
    {
        if (segmentTree is not null)
        {
            foreach (var seg in segmentTree.Query(new Envelope(px - tolerance, px + tolerance, py - tolerance, py + tolerance)))
                if (PointToSegmentDistanceSquared(px, py, ring[seg], ring[seg + 1]) <= tolSq) return true;
            return false;
        }
        for (var seg = 0; seg < ring.Length - 1; seg++)
            if (PointToSegmentDistanceSquared(px, py, ring[seg], ring[seg + 1]) <= tolSq) return true;
        return false;
    }

    private static double PointToSegmentDistanceSquared(double px, double py, Coordinate a, Coordinate b)
    {
        var abx = b.X - a.X;
        var aby = b.Y - a.Y;
        var apx = px - a.X;
        var apy = py - a.Y;
        var lenSq = abx * abx + aby * aby;
        if (lenSq <= 0) return apx * apx + apy * apy;
        var t = Math.Clamp((apx * abx + apy * aby) / lenSq, 0, 1);
        var dx = apx - abx * t;
        var dy = apy - aby * t;
        return dx * dx + dy * dy;
    }

    private void ValidateLineConflicts(CadLineRecord[] records, double minimumOverlap, CancellationToken token)
    {
        var tree = new STRtree<int>();
        for (var i = 0; i < records.Length; i++) tree.Insert(records[i].Line.EnvelopeInternal, i);
        tree.Build(); long candidates = 0, queryResults = 0;
        for (var i = 0; i < records.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var current = records[i]; var hits = tree.Query(current.Line.EnvelopeInternal);
            queryResults += hits.Count;
            if (queryResults > options.Limits.MaxTopologyQueryResults) throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var j in hits)
            {
                if (j >= i) continue;
                if (++candidates > options.Limits.MaxTopologyCandidates) throw new CadImportException("Linework spatial candidates exceed the safe topology budget.");
                var other = records[j];
                if (!current.Line.Intersects(other.Line)) continue;
                var intersection = current.Line.Intersection(other.Line);
                if (intersection.Length > minimumOverlap)
                    throw new CadImportException($"Duplicate/overlapping linework: {current.EntityType} {current.Handle} and {other.EntityType} {other.Handle} on '{current.Layer}'.");
                if (current.Line.Crosses(other.Line) && !IsNearSharedEndpoint(intersection, current.Line, other.Line, options.SnapTolerance))
                    throw new CadImportException($"Crossing linework on layer '{current.Layer}' would invent cut boundaries.");
            }
        }
    }

    private bool TryFindLineConflict(CadLineRecord[] records, double minimumOverlap, CancellationToken token, out Coordinate? conflictPoint)
    {
        conflictPoint = null;
        if (records.Length <= 1) return false;
        var tree = new STRtree<int>();
        for (var i = 0; i < records.Length; i++) tree.Insert(records[i].Line.EnvelopeInternal, i);
        tree.Build(); long candidates = 0, queryResults = 0;
        for (var i = 0; i < records.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var current = records[i]; var hits = tree.Query(current.Line.EnvelopeInternal);
            queryResults += hits.Count;
            if (queryResults > options.Limits.MaxTopologyQueryResults) throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var j in hits)
            {
                if (j >= i) continue;
                if (++candidates > options.Limits.MaxTopologyCandidates) throw new CadImportException("Linework spatial candidates exceed the safe topology budget.");
                var other = records[j];
                if (!current.Line.Intersects(other.Line)) continue;
                var intersection = current.Line.Intersection(other.Line);
                if (intersection.Length > minimumOverlap ||
                    (current.Line.Crosses(other.Line) && !IsNearSharedEndpoint(intersection, current.Line, other.Line, options.SnapTolerance)))
                {
                    conflictPoint = intersection.Coordinates.Length > 0
                        ? intersection.Coordinates[0]
                        : intersection.EnvelopeInternal.Centre;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsNearSharedEndpoint(Geometry intersection, LineString first, LineString second, double tolerance)
    {
        if (intersection.IsEmpty) return false;
        var squaredTolerance = tolerance * tolerance;
        foreach (var point in intersection.Coordinates)
        {
            if (!IsNearEndpoint(first, point, squaredTolerance) || !IsNearEndpoint(second, point, squaredTolerance))
                return false;
        }
        return true;
    }

    private static bool IsNearEndpoint(LineString line, Coordinate point, double squaredTolerance)
    {
        var coordinates = line.Coordinates;
        return DistanceSquared(coordinates[0], point) <= squaredTolerance ||
            DistanceSquared(coordinates[^1], point) <= squaredTolerance;
    }

    // Stitch near-coincident line endpoints (e.g. ULP floating-point gaps at large CAD coordinates)
    // to a single exact canonical coordinate before UnaryUnionOp / GeometrySnapper.SnapToSelf.
    // Without this, SnapToSelf can mutually snap both segments onto each other's endpoints and
    // create microscopic 1e-10 mm triangles or double-edges that look like branching nodes.
    private Geometry[] SnapNearbyEndpoints(CadLineRecord[] records, double tolerance, CancellationToken token)
    {
        var count = records.Length;
        if (count == 0) return [];
        var endpointCount = count * 2;
        var points = new Coordinate[endpointCount];
        var tree = new STRtree<int>();
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var coords = records[i].Line.Coordinates;
            points[i * 2] = coords[0];
            points[i * 2 + 1] = coords[^1];
            tree.Insert(new Envelope(coords[0]), i * 2);
            tree.Insert(new Envelope(coords[^1]), i * 2 + 1);
        }
        tree.Build();

        var parent = new int[endpointCount];
        for (var i = 0; i < endpointCount; i++) parent[i] = i;
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int a, int b)
        {
            var ra = Find(a); var rb = Find(b);
            if (ra == rb) return;
            if (ra < rb) parent[rb] = ra; else parent[ra] = rb;
        }

        var tolSq = tolerance * tolerance;
        long candidates = 0, queryResults = 0;
        for (var i = 0; i < endpointCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var p = points[i];
            var hits = tree.Query(new Envelope(p.X - tolerance, p.X + tolerance, p.Y - tolerance, p.Y + tolerance));
            queryResults += hits.Count;
            if (queryResults > options.Limits.MaxTopologyQueryResults)
                throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var j in hits)
            {
                if (j <= i) continue;
                if (++candidates > options.Limits.MaxTopologyCandidates)
                    throw new CadImportException("Linework spatial candidates exceed the safe topology budget.");
                if (DistanceSquared(p, points[j]) <= tolSq) Union(i, j);
            }
        }

        // Guard against chaining: only collapse an endpoint onto its cluster root if
        // the root is itself within tolerance (prevents drift across long chains of micro-gaps).
        var canonical = new Coordinate[endpointCount];
        for (var i = 0; i < endpointCount; i++)
        {
            var root = Find(i);
            canonical[i] = DistanceSquared(points[i], points[root]) <= tolSq ? points[root] : points[i];
        }

        var geometries = new List<Geometry>(count);
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = records[i].Line.Coordinates;
            var newStart = canonical[i * 2];
            var newEnd = canonical[i * 2 + 1];
            if (source[0].Equals2D(newStart) && source[^1].Equals2D(newEnd))
            {
                geometries.Add(records[i].Line);
                continue;
            }
            var updated = new List<Coordinate>(source.Length);
            for (var k = 0; k < source.Length; k++)
            {
                var pt = k == 0 ? newStart : k == source.Length - 1 ? newEnd : source[k];
                if (updated.Count == 0 || !updated[^1].Equals2D(pt))
                    updated.Add(pt.Copy());
            }
            if (updated.Count >= 2)
                geometries.Add(factory.CreateLineString(updated.ToArray()));
        }
        return geometries.ToArray();
    }

    private static double DistanceSquared(Coordinate first, Coordinate second)
    {
        var x = first.X - second.X; var y = first.Y - second.Y;
        return x * x + y * y;
    }

    private static IEnumerable<LineString> Lines(Geometry geometry)
    {
        if (geometry is LineString line) { yield return line; yield break; }
        if (geometry is GeometryCollection)
            for (var i = 0; i < geometry.NumGeometries; i++)
                foreach (var child in Lines(geometry.GetGeometryN(i))) yield return child;
    }

    private static int CountBranches(Geometry geometry, double tolerance, CancellationToken token, out Coordinate? firstBranch)
    {
        // UnaryUnionOp + SnapToSelf have already noded all intersections to exact
        // shared endpoint coordinates. Count only topological LineString endpoints
        // so closely spaced vertices near acute corners never merge into false branches,
        // and prune dead-end leaf spurs within tolerance (e.g. sub-micron ULP overshoots
        // left behind when snapping endpoints at large CAD coordinates onto adjacent segments).
        // Chords and real T-junctions are unaffected because chords have no degree-1 leaves
        // and real branches exceed tolerance.
        var edges = new List<((double X, double Y) Start, (double X, double Y) End, double Length)>();
        var incident = new Dictionary<(double X, double Y), List<int>>();
        foreach (var line in Lines(geometry))
        {
            token.ThrowIfCancellationRequested();
            var coordinates = line.Coordinates;
            if (coordinates.Length < 2 || line.Length <= 0) continue;
            var start = (coordinates[0].X, coordinates[0].Y);
            var end = (coordinates[^1].X, coordinates[^1].Y);
            var index = edges.Count;
            edges.Add((start, end, line.Length));
            if (!incident.TryGetValue(start, out var startEdges)) incident[start] = startEdges = [];
            startEdges.Add(index);
            if (!incident.TryGetValue(end, out var endEdges)) incident[end] = endEdges = [];
            endEdges.Add(index);
        }

        var degree = new Dictionary<(double X, double Y), int>(incident.Count);
        var prunedDepth = new Dictionary<(double X, double Y), double>(incident.Count);
        var queue = new Queue<(double X, double Y)>();
        foreach (var (node, nodeEdges) in incident)
        {
            degree[node] = nodeEdges.Count;
            if (nodeEdges.Count == 1) queue.Enqueue(node);
        }

        var removed = new bool[edges.Count];
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var node = queue.Dequeue();
            if (degree[node] != 1) continue;
            var edgeIndex = -1;
            foreach (var candidate in incident[node])
            {
                if (!removed[candidate]) { edgeIndex = candidate; break; }
            }
            if (edgeIndex < 0) continue;
            var edge = edges[edgeIndex];
            var branchLength = prunedDepth.GetValueOrDefault(node) + edge.Length;
            if (branchLength > tolerance) continue;
            removed[edgeIndex] = true;
            var other = edge.Start == node ? edge.End : edge.Start;
            degree[node]--;
            degree[other]--;
            prunedDepth[other] = Math.Max(prunedDepth.GetValueOrDefault(other), branchLength);
            if (degree[other] == 1) queue.Enqueue(other);
        }

        var count = 0;
        (double X, double Y)? best = null;
        foreach (var (node, nodeDegree) in degree)
        {
            if (nodeDegree <= 2) continue;
            count++;
            if (best is null || node.X < best.Value.X || (node.X == best.Value.X && node.Y < best.Value.Y))
                best = node;
        }
        firstBranch = best is { } b ? new Coordinate(b.X, b.Y) : null;
        return count;
    }

    private ImmutableArray<Contour> ClassifyContours(List<RingRecord> records, CancellationToken token)
    {
        var polygons = records.Select(r => r.Polygon).ToArray();
        var prepared = polygons.Select(PreparedGeometryFactory.Prepare).ToArray();
        var polygonTree = new STRtree<int>();
        for (var i = 0; i < polygons.Length; i++) polygonTree.Insert(polygons[i].EnvelopeInternal, i);
        polygonTree.Build();

        // Determine each contour's immediate enclosing parent (full containment) so
        // nested grandchildren (e.g. an island inside a single hole) are not counted
        // as separate direct parts on a rectangular outline.
        var parent = new int[records.Count];
        var directChildren = new int[records.Count];
        for (var i = 0; i < records.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var polygon = polygons[i];
            var bestParent = -1;
            var bestArea = double.PositiveInfinity;
            foreach (var j in polygonTree.Query(polygon.EnvelopeInternal))
            {
                if (j == i) continue;
                var candidateArea = polygons[j].Area;
                if (candidateArea > polygon.Area * (1 + 1e-10) && candidateArea < bestArea && prepared[j].Covers(polygon))
                {
                    bestParent = j;
                    bestArea = candidateArea;
                }
            }
            parent[i] = bestParent;
            if (bestParent >= 0) directChildren[bestParent]++;
        }

        var result = ImmutableArray.CreateBuilder<Contour>(records.Count);
        for (var i = 0; i < records.Count; i++)
        {
            token.ThrowIfCancellationRequested(); var polygon = polygons[i];
            var nested = parent[i] >= 0;
            var envelope = polygon.EnvelopeInternal; var rectangularity = polygon.Area / (envelope.Width * envelope.Height);
            var contour = new Contour($"C{i + 1:0000}", records[i].Layer, polygon,
                !nested && directChildren[i] >= 2 && rectangularity >= .95, records[i].Types);
            // Recognize each independent standard sheet, including one-part and
            // empty sheets beside a board already found by the heuristic.
            if (!nested && !contour.IsOuterCandidate && MatchesDefaultSheetSize(contour.Bounds, options.TolerantRecovery ? 0.1 : 0.01) && ToolpathPlanner.IsSheetRectangle(contour))
                contour = new(contour.Id, contour.Layer, contour.Geometry, true, contour.SourceEntityTypes);
            result.Add(contour);
        }
        for (var i = 0; i < records.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (result[i].IsOuterCandidate) continue;
            var polygon = polygons[i];
            var hasPart = false;
            foreach (var j in polygonTree.Query(polygon.EnvelopeInternal))
            {
                token.ThrowIfCancellationRequested();
                if (j == i) continue;
                if (prepared[j].ContainsProperly(polygon))
                {
                    if (result[j].IsOuterCandidate) continue;
                    if (!hasPart)
                    {
                        hasPart = true;
                        continue;
                    }
                }
                else if (!prepared[j].Intersects(polygon)) continue;

                // Touching or overlapping boundaries and deeper nesting leave
                // the intended machining side ambiguous.
                hasPart = false;
                break;
            }
            if (!hasPart) continue;
            var contour = result[i];
            result[i] = new(contour.Id, contour.Layer, polygon, contour.IsOuterCandidate, contour.SourceEntityTypes, CutSide.Inside);
        }
        return result.MoveToImmutable();
    }

    private static readonly (double Width, double Height)[] StandardSheetSizes =
    [
        (1220, 2440),
        (1220, 2745),
        (1220, 2800),
        (1830, 2440),
        (1220, 1830),
    ];

    private static bool MatchesDefaultSheetSize(Bounds2 bounds, double tolerance)
    {
        // Allow floating-point subtraction noise at translated CAD coordinates.
        bool Matches(double actual, double expected) => Math.Abs(actual - expected) <= tolerance + 1e-8;
        foreach (var (width, height) in StandardSheetSizes)
        {
            if (Matches(bounds.Width, width) && Matches(bounds.Height, height) ||
                Matches(bounds.Width, height) && Matches(bounds.Height, width))
                return true;
        }
        return false;
    }

    private static double MillimetreScale(int unit) => unit switch
    {
        0 or 4 => 1, 1 => 25.4, 2 => 304.8, 3 => 1_609_344, 5 => 10, 6 => 1000, 7 => 1_000_000,
        8 => .0000254, 9 => .0254, 10 => 914.4, 11 => .0000001, 12 => .000001, 13 => .001,
        14 => 100, 15 => 10_000, 16 => 100_000, 17 => 1_000_000_000_000,
        18 => 149_597_870_700_000, 19 => 9.4607304725808e18, 20 => 3.0856775814913673e19,
        21 => 1_200_000.0 / 3937, 22 => 100_000.0 / 3937, 23 => 3_600_000.0 / 3937, 24 => 6_336_000_000.0 / 3937,
        _ => throw new CadImportException($"Unsupported CAD unit code {unit}.")
    };
}
