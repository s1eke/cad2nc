using NetTopologySuite.Geometries;

namespace Cad2Nc.Core;

/// <summary>
/// Prunes sub-tolerance leaf spurs from noded linework and counts remaining degree &gt; 2 branch nodes.
/// </summary>
internal static class SpurPruner
{
    public static int CountBranches(Geometry geometry, double tolerance, CancellationToken token, out Coordinate? firstBranch)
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
        foreach (var line in GeometryMath.CollectLines(geometry))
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
}
