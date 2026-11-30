using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

internal enum LineConflictKind { None, Overlap, Crossing }

internal readonly record struct LineConflict(
    LineConflictKind Kind,
    CadLineRecord First,
    CadLineRecord Second,
    Coordinate? Location);

/// <summary>
/// Detects overlapping/crossing linework, partitions connected components, and deduplicates covered edges.
/// </summary>
internal static class LineConflictDetector
{
    public static void ValidateStrict(
        CadLineRecord[] records,
        double minimumOverlap,
        ImportOptions options,
        CancellationToken token)
    {
        if (!TryFindFirstConflict(records, minimumOverlap, options, token, out var conflict))
            return;

        if (conflict.Kind == LineConflictKind.Overlap)
            throw new CadImportException($"Duplicate/overlapping linework: {conflict.First.EntityType} {conflict.First.Handle} and {conflict.Second.EntityType} {conflict.Second.Handle} on '{conflict.First.Layer}'.");

        throw new CadImportException($"Crossing linework on layer '{conflict.First.Layer}' would invent cut boundaries.");
    }

    public static bool TryFindFirstConflict(
        CadLineRecord[] records,
        double minimumOverlap,
        ImportOptions options,
        CancellationToken token,
        out LineConflict conflict)
    {
        conflict = default;
        if (records.Length <= 1) return false;
        var tree = new STRtree<int>();
        for (var i = 0; i < records.Length; i++) tree.Insert(records[i].Line.EnvelopeInternal, i);
        tree.Build();
        long candidates = 0, queryResults = 0;
        for (var i = 0; i < records.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var current = records[i];
            var hits = tree.Query(current.Line.EnvelopeInternal);
            queryResults += hits.Count;
            if (queryResults > options.Limits.MaxTopologyQueryResults)
                throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var j in hits)
            {
                if (j >= i) continue;
                if (++candidates > options.Limits.MaxTopologyCandidates)
                    throw new CadImportException("Linework spatial candidates exceed the safe topology budget.");
                var other = records[j];
                if (!current.Line.Intersects(other.Line)) continue;
                var intersection = current.Line.Intersection(other.Line);
                if (intersection.Length > minimumOverlap)
                {
                    conflict = new(LineConflictKind.Overlap, current, other, IntersectionLocation(intersection));
                    return true;
                }
                if (current.Line.Crosses(other.Line) && !IsNearSharedEndpoint(intersection, current.Line, other.Line, options.SnapTolerance))
                {
                    conflict = new(LineConflictKind.Crossing, current, other, IntersectionLocation(intersection));
                    return true;
                }
            }
        }
        return false;
    }

    public static List<CadLineRecord[]> PartitionConnectedComponents(
        CadLineRecord[] records,
        double snapTolerance,
        ImportLimits limits,
        CancellationToken token)
    {
        var count = records.Length;
        if (count == 0) return [];
        if (count == 1) return [records];

        var tree = new STRtree<int>();
        for (var i = 0; i < count; i++) tree.Insert(records[i].Line.EnvelopeInternal, i);
        tree.Build();

        var dsu = new DisjointSet(count);
        long candidates = 0, queryResults = 0;
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var env = new Envelope(records[i].Line.EnvelopeInternal);
            if (snapTolerance > 0) env.ExpandBy(snapTolerance);
            var hits = tree.Query(env);
            queryResults += hits.Count;
            if (queryResults > limits.MaxTopologyQueryResults)
                throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var j in hits)
            {
                if (j <= i) continue;
                if (++candidates > limits.MaxTopologyCandidates)
                    throw new CadImportException("Linework spatial candidates exceed the safe topology budget.");
                if (dsu.Find(i) == dsu.Find(j)) continue;
                var connected = snapTolerance > 0
                    ? records[i].Line.Distance(records[j].Line) <= snapTolerance
                    : records[i].Line.Intersects(records[j].Line);
                if (connected) dsu.Union(i, j);
            }
        }

        var groups = new Dictionary<int, List<CadLineRecord>>();
        for (var i = 0; i < count; i++)
        {
            var root = dsu.Find(i);
            if (!groups.TryGetValue(root, out var list)) groups[root] = list = [];
            list.Add(records[i]);
        }
        return groups.OrderBy(p => p.Key).Select(p => p.Value.ToArray()).ToList();
    }

    public static CadLineRecord[] DeduplicateCoveredEdges(
        CadLineRecord[] component,
        double minimumIssueLength,
        double dupTol,
        ImportLimits limits,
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
            if (queryResults > limits.MaxTopologyQueryResults)
                throw new CadImportException("Linework spatial queries exceed the safe topology budget.");
            foreach (var otherPos in hits)
            {
                if (otherPos >= pos || dropped[otherPos]) continue;
                if (++candidates > limits.MaxTopologyCandidates)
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

    private static Coordinate IntersectionLocation(Geometry intersection) =>
        intersection.Coordinates.Length > 0
            ? intersection.Coordinates[0]
            : intersection.EnvelopeInternal.Centre;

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
        return GeometryMath.DistanceSquared(coordinates[0], point) <= squaredTolerance ||
            GeometryMath.DistanceSquared(coordinates[^1], point) <= squaredTolerance;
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
            GeometryMath.AreVerticesAndMidpointsWithinDistance(candidate.Coordinates, coverer.Coordinates, dupTol, isClosedRing: false) &&
            GeometryMath.AreVerticesAndMidpointsWithinDistance(coverer.Coordinates, candidate.Coordinates, dupTol, isClosedRing: false))
            return true;

        // Shorter collinear duplicate shifted by sub-micron floating-point drift.
        var nearTol = Math.Min(dupTol, minimumIssueLength);
        if (nearTol > 0 && candidate.Length > nearTol * 4 &&
            candidate.Length <= coverer.Length + nearTol &&
            GeometryMath.AreVerticesAndMidpointsWithinDistance(candidate.Coordinates, coverer.Coordinates, nearTol, isClosedRing: false))
            return true;

        return false;
    }
}
