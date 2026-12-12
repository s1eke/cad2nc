using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

/// <summary>Exact minimum distance to another profile, optionally capped by the sheet edge.</summary>
internal sealed class BoundaryDistanceIndex
{
    private sealed record Entry(int Index, Geometry Boundary, Envelope Box);
    private readonly STRtree<Entry> tree = new();
    private readonly Envelope extent = new();
    private readonly double firstRadius;
    private readonly CancellationToken token;

    public BoundaryDistanceIndex(IEnumerable<Geometry> boundaries, CancellationToken token)
    {
        this.token = token;
        var count = 0;
        foreach (var boundary in boundaries)
        {
            token.ThrowIfCancellationRequested();
            var box = boundary.EnvelopeInternal;
            extent.ExpandToInclude(box);
            tree.Insert(box, new Entry(count++, boundary, box));
        }
        tree.Build();
        // This estimate only affects the number of expansion steps, never the result.
        firstRadius = count > 12 ? Math.Max(1, 0.5 * Math.Sqrt(extent.Area / count)) : double.PositiveInfinity;
    }

    public double NearestOther(Point point, int excluded, double upperBound)
    {
        var score = upperBound;
        var limit = score;
        if (!double.IsFinite(limit))
        {
            var combined = new Envelope(extent);
            combined.ExpandToInclude(point.X, point.Y);
            limit = double.Hypot(combined.Width, combined.Height) + 1;
        }
        // Grow a square until the best known distance fits inside it. Any boundary
        // closer than that distance must intersect the square, even if its envelope
        // contains the query point. Round outwards at large CAD coordinate offsets.
        var radius = Math.Min(firstRadius, limit);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var query = new Envelope(Math.BitDecrement(point.X - radius), Math.BitIncrement(point.X + radius),
                Math.BitDecrement(point.Y - radius), Math.BitIncrement(point.Y + radius));
            foreach (var entry in tree.Query(query))
            {
                if (entry.Index == excluded) continue;
                token.ThrowIfCancellationRequested();
                var box = entry.Box;
                var bound = Math.BitIncrement(score);
                if (box.MinX - point.X > bound || point.X - box.MaxX > bound ||
                    box.MinY - point.Y > bound || point.Y - box.MaxY > bound) continue;
                score = Math.Min(score, entry.Boundary.Distance(point));
            }
            if (score <= radius || radius >= limit || !double.IsFinite(radius)) return score;
            radius = Math.Min(score, Math.Min(limit, radius * 2));
        }
    }
}
