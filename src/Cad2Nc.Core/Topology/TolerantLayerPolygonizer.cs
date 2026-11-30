using System.Globalization;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Overlay.Snap;
using NetTopologySuite.Operation.Polygonize;
using NetTopologySuite.Operation.Union;

namespace Cad2Nc.Core;

/// <summary>
/// Shared strict and tolerant layer polygonization pipeline with component isolation.
/// </summary>
internal sealed class TolerantLayerPolygonizer
{
    private readonly ImportOptions options;
    private readonly GeometryFactory factory;
    private readonly Func<CadLineRecord[], CancellationToken, Geometry>? nodeOverride;

    public TolerantLayerPolygonizer(
        ImportOptions options,
        GeometryFactory factory,
        Func<CadLineRecord[], CancellationToken, Geometry>? nodeOverride = null)
    {
        this.options = options;
        this.factory = factory;
        this.nodeOverride = nodeOverride;
    }

    private sealed record NodedLayerResult(
        List<Polygon> ValidRings,
        int OpenIssues,
        int BranchCount,
        Coordinate? FirstBranch,
        bool HasInvalidRing,
        Coordinate? InvalidRingCenter);

    public void PolygonizeLayerStrict(
        string layer,
        CadLineRecord[] sourceLines,
        double minimumIssueLength,
        List<CadGeometryExtractor.RingRecord> result,
        Dictionary<string, string> seenRings,
        List<Diagnostic> diagnostics,
        CancellationToken token)
    {
        LineConflictDetector.ValidateStrict(sourceLines, minimumIssueLength, options, token);
        try
        {
            var nodedResult = NodeAndPolygonize(sourceLines, minimumIssueLength, token);
            if (nodedResult.BranchCount > 0)
                throw new CadImportException($"Machining layer '{layer}' contains {nodedResult.BranchCount} crossing or branching node(s); polygonization would invent cut boundaries.");
            if (nodedResult.HasInvalidRing)
                throw new CadImportException($"Layer '{layer}' generated an invalid ring; partial NC output is not allowed.");
            if (nodedResult.OpenIssues > 0)
                diagnostics.Add(new("geometry.open_linework",
                    $"图层「{layer}」有 {nodedResult.OpenIssues} 段 open or invalid linework，未生成轮廓。",
                    RequiresConfirmation: true, Count: nodedResult.OpenIssues));

            var types = sourceLines.Select(r => r.EntityType).Distinct().Order(StringComparer.Ordinal).ToArray();
            RegisterRings(layer, nodedResult.ValidRings, types, result, seenRings, crossLayerDuplicates: null, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (CadImportException) { throw; }
        catch (Exception ex)
        {
            throw new CadImportException($"Layer '{layer}' could not be processed completely; stopped to prevent partial NC output.", ex);
        }
    }

    public void PolygonizeLayerTolerant(
        string layer,
        CadLineRecord[] sourceLines,
        double minimumIssueLength,
        List<CadGeometryExtractor.RingRecord> result,
        Dictionary<string, string> seenRings,
        Dictionary<(string Previous, string Current), int> crossLayerDuplicates,
        List<Diagnostic> diagnostics,
        CancellationToken token)
    {
        var components = LineConflictDetector.PartitionConnectedComponents(sourceLines, options.SnapTolerance, options.Limits, token);
        var dupTol = Math.Max(options.SnapTolerance, minimumIssueLength);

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
                var deduped = LineConflictDetector.DeduplicateCoveredEdges(
                    component, minimumIssueLength, dupTol, options.Limits, token, out var droppedDuplicates);
                layerDuplicateEdges += droppedDuplicates;
                if (deduped.Length == 0) continue;

                if (LineConflictDetector.TryFindFirstConflict(deduped, minimumIssueLength, options, token, out var conflict))
                {
                    RecordConflict(conflict.Location, deduped);
                    continue;
                }

                var nodedResult = NodeAndPolygonize(deduped, minimumIssueLength, token);
                if (nodedResult.BranchCount > 0)
                {
                    RecordConflict(nodedResult.FirstBranch, deduped);
                    continue;
                }
                if (nodedResult.HasInvalidRing)
                {
                    RecordConflict(nodedResult.InvalidRingCenter, deduped);
                    continue;
                }

                layerOpenIssues += nodedResult.OpenIssues;
                var types = deduped.Select(r => r.EntityType).Distinct().Order(StringComparer.Ordinal).ToArray();
                RegisterRings(layer, nodedResult.ValidRings, types, result, seenRings, crossLayerDuplicates, token);
            }
            catch (OperationCanceledException) { throw; }
            catch (CadImportException) { throw; }
            // Only isolate known geometric/topological failures from NTS polygonization
            // or malformed ring construction; unexpected internal bugs (e.g. NullReferenceException)
            // must propagate instead of being mislabeled as crossing/branching linework.
            catch (TopologyException)
            {
                RecordConflict(null, component);
            }
            catch (ArgumentException)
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

    private NodedLayerResult NodeAndPolygonize(CadLineRecord[] lines, double minimumIssueLength, CancellationToken token)
    {
        Geometry noded;
        if (nodeOverride is not null)
        {
            noded = nodeOverride(lines, token);
        }
        else
        {
            var inputGeometries = options.SnapTolerance > 0
                ? EndpointStitcher.SnapNearbyEndpoints(lines, options.SnapTolerance, options.Limits, factory, token)
                : lines.Select(r => (Geometry)r.Line).ToArray();
            if (inputGeometries.Length == 0)
                return new([], 0, 0, null, false, null);

            noded = UnaryUnionOp.Union(inputGeometries);
            if (options.SnapTolerance > 0)
                noded = UnaryUnionOp.Union(GeometrySnapper.SnapToSelf(noded, options.SnapTolerance, false));
        }

        var branchSpurTolerance = Math.Max(options.SnapTolerance, minimumIssueLength);
        var branches = SpurPruner.CountBranches(noded, branchSpurTolerance, token, out var firstBranch);
        if (branches > 0)
            return new([], 0, branches, firstBranch, false, null);

        var polygonizer = new Polygonizer();
        polygonizer.Add(noded);
        var faces = polygonizer.GetPolygons();
        var minimumArea = Math.Max(options.SnapTolerance * options.SnapTolerance, 1e-10);
        var validRings = new List<Polygon>();

        foreach (var face in faces.Cast<Polygon>())
        {
            if (!TryCollectRing((LinearRing)face.ExteriorRing, minimumArea, validRings, token, out var invalidCenter))
                return new([], 0, 0, null, true, invalidCenter);
            for (var hole = 0; hole < face.NumInteriorRings; hole++)
            {
                if (!TryCollectRing((LinearRing)face.GetInteriorRingN(hole), minimumArea, validRings, token, out invalidCenter))
                    return new([], 0, 0, null, true, invalidCenter);
            }
        }

        var openIssues = polygonizer.GetDangles().Count(g => g.Length > minimumIssueLength) +
            polygonizer.GetCutEdges().Count(g => g.Length > minimumIssueLength) +
            polygonizer.GetInvalidRingLines().Count(g => g.Length > minimumIssueLength);

        return new(validRings, openIssues, 0, null, false, null);
    }

    private bool TryCollectRing(
        LinearRing ring,
        double minimumArea,
        List<Polygon> destination,
        CancellationToken token,
        out Coordinate? invalidCenter)
    {
        token.ThrowIfCancellationRequested();
        var polygon = factory.CreatePolygon((LinearRing)ring.Copy());
        if (!polygon.IsValid)
        {
            invalidCenter = polygon.EnvelopeInternal.Centre;
            return false;
        }
        if (polygon.Area > minimumArea) destination.Add(polygon);
        invalidCenter = null;
        return true;
    }

    private void RegisterRings(
        string layer,
        List<Polygon> rings,
        string[] types,
        List<CadGeometryExtractor.RingRecord> result,
        Dictionary<string, string> seenRings,
        Dictionary<(string Previous, string Current), int>? crossLayerDuplicates,
        CancellationToken token)
    {
        foreach (var polygon in rings)
        {
            token.ThrowIfCancellationRequested();
            var normalized = (Polygon)polygon.Copy();
            normalized.Normalize();
            var key = Convert.ToHexString(normalized.AsBinary());
            if (seenRings.TryGetValue(key, out var previousLayer))
            {
                if (previousLayer == layer) continue;
                if (crossLayerDuplicates is null)
                    throw new CadImportException($"Identical closed machining contours on layers '{previousLayer}' and '{layer}'; duplicate cutting is not allowed.");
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

    private static Coordinate ComponentCenter(CadLineRecord[] component)
    {
        var env = new Envelope();
        foreach (var record in component) env.ExpandToInclude(record.Line.EnvelopeInternal);
        return env.IsNull ? new Coordinate(0, 0) : env.Centre;
    }
}
