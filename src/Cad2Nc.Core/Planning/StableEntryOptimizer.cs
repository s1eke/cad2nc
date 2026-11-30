using System.Collections.Immutable;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

internal sealed record StableSheet(string Id, Polygon Geometry);

/// <summary>
/// Selects deterministic, clearance-maximizing entry points (and ramp release points)
/// along each closed route without re-offsetting geometry.
/// </summary>
internal static class StableEntryOptimizer
{
    private static readonly GeometryFactory Factory = new();

    private sealed record ReferenceBoundary(int ProfileIndex, Geometry Boundary);
    private readonly record struct EntryChoice(Point2 Point, Point2 QuantizedPoint, bool IsVertex,
        int SegmentIndex, double QuantizedScore);

    /// <summary>
    /// Resolves a stock contour for stability scoring without making stock
    /// discovery a planning error.
    /// </summary>
    public static StableSheet? ResolveStableSheet(
        PlanningRequest request,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        var requestedId = request.Workpiece?.SheetContourId;
        if (!string.IsNullOrWhiteSpace(requestedId))
        {
            var explicitContour = request.Document.Contours.FirstOrDefault(c => c.Id == requestedId);
            if (explicitContour is not null && SheetGeometry.IsSheetRectangle(explicitContour))
                return new(explicitContour.Id, explicitContour.Geometry);

            AddStableSheetDiagnostic(diagnostics,
                "指定母板不存在或不是可信的轴向矩形；安全下刀点仍会参考其他成品边，但无法评估板边距离。",
                requestedId is null ? [] : [requestedId]);
            return null;
        }

        var candidates = SheetGeometry.FindSheetCandidates(request.Document);
        if (candidates.Count == 1)
            return new(candidates[0].Id, candidates[0].Geometry);

        var message = candidates.Count == 0
            ? "未找到唯一可信的母板边界；安全下刀点仍会参考其他成品边，但无法评估板边距离。"
            : "存在多个母板候选且未指定母板；安全下刀点仍会参考其他成品边，但无法确定板边距离。";
        AddStableSheetDiagnostic(diagnostics, message, candidates.Select(c => c.Id).ToImmutableArray());
        return null;
    }

    public static int StabilityRank(PlanningSource source, StableSheet? sheet) =>
        source.Inside ? 0 : (source.OuterCandidate || sheet?.Id == source.Id ? 2 : 1);

    public static List<Toolpath> ChooseStableEntries(
        IReadOnlyList<Toolpath> paths,
        IReadOnlyList<PlanningProfile> profiles,
        StableSheet? sheet,
        Point2 origin,
        ConversionConfig config,
        ImmutableArray<Diagnostic>.Builder diagnostics,
        CancellationToken cancellationToken)
    {
        var hasOtherReferences = profiles.Count > 1;
        var referenceTree = new STRtree<ReferenceBoundary>();
        var allReferenceBounds = new Envelope();
        if (hasOtherReferences)
        {
            for (var i = 0; i < profiles.Count; i++)
            {
                var boundary = profiles[i].Geometry.Boundary;
                referenceTree.Insert(boundary.EnvelopeInternal, new(i, boundary));
                allReferenceBounds.ExpandToInclude(boundary.EnvelopeInternal);
            }
            referenceTree.Build();
        }
        var sheetBoundary = sheet?.Geometry.Boundary;
        var preparedSheet = sheet is null ? null : PreparedGeometryFactory.Prepare(sheet.Geometry);

        var chosen = new List<Toolpath>(paths.Count);
        for (var pathIndex = 0; pathIndex < paths.Count; pathIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = paths[pathIndex];
            if (!hasOtherReferences && sheet is null)
            {
                AddEntryFallbackDiagnostic(diagnostics, path.ContourId,
                    "没有可评分的安全参考几何，保留原左下角起点。");
                chosen.Add(path);
                continue;
            }

            var best = FindBestEntryCandidate(path, pathIndex, origin, config, hasOtherReferences,
                referenceTree, allReferenceBounds, sheetBoundary, preparedSheet, cancellationToken);
            if (best is not { } winner)
            {
                AddEntryFallbackDiagnostic(diagnostics, path.ContourId,
                    "候选下刀点在 0.001 mm 量化后全部退化，保留原左下角起点。");
                chosen.Add(path);
                continue;
            }
            var route = winner.IsVertex
                ? RotateAtVertex(path.Points, winner.SegmentIndex)
                : RotateAtSegmentMidpoint(path.Points, winner.SegmentIndex, winner.Point);
            chosen.Add(path with { Points = route });
        }
        return chosen;
    }

    private static void AddStableSheetDiagnostic(
        ImmutableArray<Diagnostic>.Builder diagnostics,
        string message,
        ImmutableArray<string> contourIds)
    {
        if (diagnostics.Any(d => d.Code == "plan.stable_sheet_unknown")) return;
        diagnostics.Add(new("plan.stable_sheet_unknown", message, DiagnosticSeverity.Warning,
            RequiresConfirmation: false, RelatedField: "SheetContourId", RelatedContourIds: contourIds));
    }

    private static void AddEntryFallbackDiagnostic(
        ImmutableArray<Diagnostic>.Builder diagnostics,
        string contourId,
        string reason)
    {
        diagnostics.Add(new("plan.stable_entry_fallback", $"轮廓 {contourId}{reason}",
            DiagnosticSeverity.Warning, contourId, RequiresConfirmation: false,
            RelatedField: "PrioritizePartStability", RelatedContourIds: [contourId]));
    }

    private static EntryChoice? FindBestEntryCandidate(
        Toolpath path,
        int pathIndex,
        Point2 origin,
        ConversionConfig config,
        bool hasOtherReferences,
        STRtree<ReferenceBoundary> referenceTree,
        Envelope allReferenceBounds,
        Geometry? sheetBoundary,
        IPreparedGeometry? preparedSheet,
        CancellationToken cancellationToken)
    {
        var points = path.Points;
        if (points.Length < 4 || points[0] != points[^1]) return null;
        var openCount = points.Length - 1;
        var relativeBase = new Point2[points.Length];
        for (var i = 0; i < points.Length; i++)
            relativeBase[i] = new Point2(points[i].X - origin.X, points[i].Y - origin.Y);
        if (!RouteGeometryHelper.TryQuantizeClosedRoute(relativeBase, out var baseQuantized))
            return null;

        var isRamp = config.Machining.EntryMode == EntryMode.Ramp;
        var rampLength = config.Machining.RampLength;
        EntryChoice? best = null;

        void Consider(EntryChoice candidate)
        {
            if (best is null || IsBetterEntry(candidate, best.Value))
                best = candidate;
        }

        for (var vertexIndex = 0; vertexIndex < openCount; vertexIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Point2? release = null;
            if (isRamp)
            {
                if (!RouteGeometryHelper.TryAdvanceAlongQuantizedRoute(baseQuantized, vertexIndex,
                        rampLength, out var pos, out var hasMovement) || !hasMovement)
                    continue;
                release = ToCadCoordinates(pos.Point, origin);
            }
            var candidate = points[vertexIndex];
            var score = EntryScore(candidate, release, pathIndex, config, hasOtherReferences,
                referenceTree, allReferenceBounds, sheetBoundary, preparedSheet);
            if (!double.IsFinite(score)) continue;
            Consider(new(candidate, RouteGeometryHelper.Quantize(candidate), true, vertexIndex,
                RouteGeometryHelper.Quantize(score)));
        }

        var relativeMidBuffer = new Point2[openCount + 2];
        for (var segmentIndex = 0; segmentIndex < openCount; segmentIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var a = points[segmentIndex];
            var b = points[segmentIndex + 1];
            var midpoint = new Point2((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            var qa = baseQuantized.Points[segmentIndex];
            var qb = baseQuantized.Points[segmentIndex + 1];
            var relMid = new Point2(midpoint.X - origin.X, midpoint.Y - origin.Y);
            var qm = RouteGeometryHelper.Quantize(relMid);
            if (qa == qb || qm == qa || qm == qb) continue;

            var collinear = qa.X == qb.X && qm.X == qa.X ||
                qa.Y == qb.Y && qm.Y == qa.Y ||
                Math.Abs((qm.X - qa.X) * (qb.Y - qa.Y) - (qm.Y - qa.Y) * (qb.X - qa.X)) <= 1e-12;
            RouteGeometryHelper.QuantizedRoute midQuantized = default;
            if (!collinear)
            {
                relativeMidBuffer[0] = relMid;
                for (var offset = 1; offset <= openCount; offset++)
                    relativeMidBuffer[offset] = relativeBase[(segmentIndex + offset) % openCount];
                relativeMidBuffer[openCount + 1] = relMid;
                if (!RouteGeometryHelper.TryQuantizeClosedRoute(relativeMidBuffer, out midQuantized))
                    continue;
            }
            else if (isRamp)
            {
                midQuantized = BuildCollinearMidpointQuantizedRoute(baseQuantized, segmentIndex, qm);
            }

            Point2? release = null;
            if (isRamp)
            {
                if (!RouteGeometryHelper.TryAdvanceAlongQuantizedRoute(midQuantized, 0,
                        rampLength, out var pos, out var hasMovement) || !hasMovement)
                    continue;
                release = ToCadCoordinates(pos.Point, origin);
            }
            var score = EntryScore(midpoint, release, pathIndex, config, hasOtherReferences,
                referenceTree, allReferenceBounds, sheetBoundary, preparedSheet);
            if (!double.IsFinite(score)) continue;
            Consider(new(midpoint, RouteGeometryHelper.Quantize(midpoint), false, segmentIndex,
                RouteGeometryHelper.Quantize(score)));
        }

        return best;
    }

    private static RouteGeometryHelper.QuantizedRoute BuildCollinearMidpointQuantizedRoute(
        RouteGeometryHelper.QuantizedRoute baseQuantized, int segmentIndex, Point2 quantizedMidpoint)
    {
        var openCount = baseQuantized.SegmentLengths.Length;
        var points = ImmutableArray.CreateBuilder<Point2>(openCount + 2);
        var lengths = ImmutableArray.CreateBuilder<double>(openCount + 1);
        points.Add(quantizedMidpoint);
        for (var offset = 1; offset <= openCount; offset++)
            points.Add(baseQuantized.Points[(segmentIndex + offset) % openCount]);
        points.Add(quantizedMidpoint);

        var firstLen = GeometryMath.Distance(quantizedMidpoint, points[1]);
        var lastLen = GeometryMath.Distance(points[openCount], quantizedMidpoint);
        lengths.Add(firstLen);
        var perimeter = firstLen;
        for (var offset = 1; offset < openCount; offset++)
        {
            var len = baseQuantized.SegmentLengths[(segmentIndex + offset) % openCount];
            lengths.Add(len);
            perimeter += len;
        }
        lengths.Add(lastLen);
        perimeter += lastLen;
        return new(points.MoveToImmutable(), lengths.MoveToImmutable(), perimeter);
    }

    private static bool IsBetterEntry(EntryChoice candidate, EntryChoice current)
    {
        var cmp = candidate.QuantizedScore.CompareTo(current.QuantizedScore);
        if (cmp != 0) return cmp > 0;
        if (candidate.IsVertex != current.IsVertex) return candidate.IsVertex;
        cmp = candidate.QuantizedPoint.X.CompareTo(current.QuantizedPoint.X);
        if (cmp != 0) return cmp < 0;
        cmp = candidate.QuantizedPoint.Y.CompareTo(current.QuantizedPoint.Y);
        if (cmp != 0) return cmp < 0;
        cmp = candidate.Point.X.CompareTo(current.Point.X);
        if (cmp != 0) return cmp < 0;
        cmp = candidate.Point.Y.CompareTo(current.Point.Y);
        if (cmp != 0) return cmp < 0;
        return candidate.SegmentIndex < current.SegmentIndex;
    }

    private static double EntryScore(
        Point2 start,
        Point2? release,
        int pathIndex,
        ConversionConfig config,
        bool hasOtherReferences,
        STRtree<ReferenceBoundary> referenceTree,
        Envelope allReferenceBounds,
        Geometry? sheetBoundary,
        IPreparedGeometry? preparedSheet)
    {
        var startScore = PointSafetyScore(start, pathIndex, hasOtherReferences, referenceTree,
            allReferenceBounds, sheetBoundary, preparedSheet);
        if (!double.IsFinite(startScore)) return double.NaN;
        if (config.Machining.EntryMode != EntryMode.Ramp) return startScore;
        if (release is not { } releasePoint) return double.NaN;
        var releaseScore = PointSafetyScore(releasePoint, pathIndex, hasOtherReferences, referenceTree,
            allReferenceBounds, sheetBoundary, preparedSheet);
        return double.IsFinite(releaseScore) ? Math.Min(startScore, releaseScore) : double.NaN;
    }

    private static double PointSafetyScore(
        Point2 point,
        int pathIndex,
        bool hasOtherReferences,
        STRtree<ReferenceBoundary> referenceTree,
        Envelope allReferenceBounds,
        Geometry? sheetBoundary,
        IPreparedGeometry? preparedSheet)
    {
        var pointGeometry = Factory.CreatePoint(new Coordinate(point.X, point.Y));
        var score = double.PositiveInfinity;
        if (sheetBoundary is not null && preparedSheet is not null)
        {
            var distance = sheetBoundary.Distance(pointGeometry);
            if (!preparedSheet.Covers(pointGeometry))
                return -distance;
            score = distance;
        }
        if (!hasOtherReferences) return score;

        if (double.IsFinite(score))
        {
            foreach (var reference in referenceTree.Query(GeometryMath.ExpandedEnvelope(pointGeometry, score)))
            {
                if (reference.ProfileIndex == pathIndex) continue;
                score = Math.Min(score, reference.Boundary.Distance(pointGeometry));
            }
            return score;
        }

        var combined = new Envelope(allReferenceBounds);
        combined.ExpandToInclude(point.X, point.Y);
        var limit = Math.Sqrt(combined.Width * combined.Width + combined.Height * combined.Height) + 1;
        var radius = Math.Max(1.0, limit * 0.05);
        var searchedRadius = 0d;
        while (double.IsPositiveInfinity(score))
        {
            searchedRadius = radius;
            foreach (var reference in referenceTree.Query(GeometryMath.ExpandedEnvelope(pointGeometry, radius)))
            {
                if (reference.ProfileIndex == pathIndex) continue;
                score = Math.Min(score, reference.Boundary.Distance(pointGeometry));
            }
            if (radius >= limit) break;
            radius = Math.Min(limit, radius * 2);
        }
        if (double.IsFinite(score) && score > searchedRadius)
        {
            foreach (var reference in referenceTree.Query(GeometryMath.ExpandedEnvelope(pointGeometry, score)))
            {
                if (reference.ProfileIndex == pathIndex) continue;
                score = Math.Min(score, reference.Boundary.Distance(pointGeometry));
            }
        }
        return score;
    }

    private static ImmutableArray<Point2> RotateAtVertex(IReadOnlyList<Point2> points, int vertexIndex)
    {
        var openCount = points.Count - 1;
        var result = ImmutableArray.CreateBuilder<Point2>(openCount + 1);
        for (var offset = 0; offset < openCount; offset++)
            result.Add(points[(vertexIndex + offset) % openCount]);
        result.Add(result[0]);
        return result.ToImmutable();
    }

    private static ImmutableArray<Point2> RotateAtSegmentMidpoint(IReadOnlyList<Point2> points,
        int segmentIndex, Point2 midpoint)
    {
        var openCount = points.Count - 1;
        var result = ImmutableArray.CreateBuilder<Point2>(openCount + 2);
        result.Add(midpoint);
        for (var offset = 1; offset <= openCount; offset++)
            result.Add(points[(segmentIndex + offset) % openCount]);
        result.Add(midpoint);
        return result.ToImmutable();
    }

    private static Point2 ToCadCoordinates(Point2 relative, Point2 origin) =>
        new(GeometryMath.CleanZero(relative.X + origin.X), GeometryMath.CleanZero(relative.Y + origin.Y));
}
