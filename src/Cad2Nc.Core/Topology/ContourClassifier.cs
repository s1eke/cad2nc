using System.Collections.Immutable;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

/// <summary>
/// Classifies extracted closed rings into stock sheet outer candidates, parts, and inner holes.
/// Uses <see cref="SheetGeometry"/> directly with no dependency on <see cref="ToolpathPlanner"/>.
/// </summary>
internal static class ContourClassifier
{
    public static ImmutableArray<Contour> ClassifyContours(
        List<CadGeometryExtractor.RingRecord> records,
        ImportOptions options,
        CancellationToken token, List<SheetMatch>? matches = null)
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
            token.ThrowIfCancellationRequested();
            var polygon = polygons[i];
            var nested = parent[i] >= 0;
            var envelope = polygon.EnvelopeInternal;
            var rectangularity = polygon.Area / (envelope.Width * envelope.Height);
            var contour = new Contour($"C{i + 1:0000}", records[i].Layer, polygon,
                !nested && directChildren[i] >= 2 && rectangularity >= .95, records[i].Types);
            if (contour.IsOuterCandidate && SheetGeometry.IsSheetRectangle(contour))
                matches?.Add(new(contour.Id, "enclosing_rectangle"));
            // Recognize each independent standard sheet, including one-part and
            // empty sheets beside a board already found by the heuristic.
            if (!nested && !contour.IsOuterCandidate &&
                SheetGeometry.MatchesDefaultSheetSize(contour.Bounds, options.SheetSizeToleranceMm) &&
                SheetGeometry.IsSheetRectangle(contour))
            {
                matches?.Add(new(contour.Id, "standard_size"));
                contour = new(contour.Id, contour.Layer, contour.Geometry, true, contour.SourceEntityTypes);
            }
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
}
