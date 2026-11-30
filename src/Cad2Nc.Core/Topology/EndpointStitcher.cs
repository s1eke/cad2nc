using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

/// <summary>
/// Stitches near-coincident line endpoints (e.g. ULP floating-point gaps at large CAD coordinates)
/// to a single canonical coordinate before UnaryUnionOp / GeometrySnapper.SnapToSelf.
/// </summary>
internal static class EndpointStitcher
{
    public static Geometry[] SnapNearbyEndpoints(
        CadLineRecord[] records,
        double tolerance,
        ImportLimits limits,
        GeometryFactory factory,
        CancellationToken token)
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

        var dsu = new DisjointSet(endpointCount);
        var tolSq = tolerance * tolerance;
        long candidates = 0, queryResults = 0;
        for (var i = 0; i < endpointCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var p = points[i];
            var hits = tree.Query(new Envelope(p.X - tolerance, p.X + tolerance, p.Y - tolerance, p.Y + tolerance));
            queryResults += hits.Count;
            if (queryResults > limits.MaxTopologyQueryResults)
                throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var j in hits)
            {
                if (j <= i) continue;
                if (++candidates > limits.MaxTopologyCandidates)
                    throw new CadImportException("Linework spatial candidates exceed the safe topology budget.");
                if (GeometryMath.DistanceSquared(p, points[j]) <= tolSq) dsu.Union(i, j);
            }
        }

        // Guard against chaining: only collapse an endpoint onto its cluster root if
        // the root is itself within tolerance (prevents drift across long chains of micro-gaps).
        var canonical = new Coordinate[endpointCount];
        for (var i = 0; i < endpointCount; i++)
        {
            var root = dsu.Find(i);
            canonical[i] = GeometryMath.DistanceSquared(points[i], points[root]) <= tolSq ? points[root] : points[i];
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
}
