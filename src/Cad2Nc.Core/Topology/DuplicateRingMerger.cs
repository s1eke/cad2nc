using NetTopologySuite.Geometries;
using NetTopologySuite.Precision;

namespace Cad2Nc.Core;

/// <summary>
/// Deduplicates topologically identical closed rings returned by polygonization across
/// precision boundaries without altering the machining geometry itself.
/// </summary>
internal static class DuplicateRingMerger
{
    public static List<CadGeometryExtractor.RingRecord> MergeDuplicateRings(
        List<CadGeometryExtractor.RingRecord> records,
        ImportOptions options,
        CancellationToken token,
        Dictionary<(string Previous, string Current), int>? crossLayerDuplicates = null)
    {
        const double tolerance = GeometryTolerances.DuplicateRingTolerance;
        const double cellSize = GeometryTolerances.DuplicateRingCellSize;
        var precision = new PrecisionModel(10_000_000d);
        var buckets = new Dictionary<(long X, long Y), List<(int Index, Polygon? Reduced, Envelope Bounds)>>();
        var result = new List<CadGeometryExtractor.RingRecord>();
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
        return GeometryMath.AreVerticesAndMidpointsWithinDistance(a, b, tolerance, isClosedRing: true) &&
            GeometryMath.AreVerticesAndMidpointsWithinDistance(b, a, tolerance, isClosedRing: true);
    }
}
