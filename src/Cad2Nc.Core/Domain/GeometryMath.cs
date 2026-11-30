using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

/// <summary>
/// Consolidated Euclidean math, 0.001 mm axis quantization, and NTS geometry collection helpers.
/// </summary>
internal static class GeometryMath
{
    public static double Distance(Point2 a, Point2 b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static double DistanceSquared(Coordinate first, Coordinate second)
    {
        var dx = first.X - second.X;
        var dy = first.Y - second.Y;
        return dx * dx + dy * dy;
    }

    public static double DistanceSquared(double ax, double ay, double bx, double by)
    {
        var dx = ax - bx;
        var dy = ay - by;
        return dx * dx + dy * dy;
    }

    public static double PointToSegmentDistanceSquared(double px, double py, Coordinate a, Coordinate b)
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

    /// <summary>
    /// Rounds to the 0.001 mm NC grid using MidpointRounding.AwayFromZero and cleans up -0.0.
    /// Shared by RouteGeometryHelper and NC post-processors so planning and NC emission agree.
    /// </summary>
    public static double QuantizeAxis(double value)
    {
        if (!double.IsFinite(value)) return value;
        if (Math.Abs(value) < GeometryTolerances.HalfAxisResolution) return 0;
        var rounded = Math.Round(value, 3, MidpointRounding.AwayFromZero);
        return rounded == 0 ? 0 : rounded;
    }

    public static Point2 QuantizeAxis(Point2 point) => new(QuantizeAxis(point.X), QuantizeAxis(point.Y));

    public static double CleanZero(double value) => Math.Abs(value) < GeometryTolerances.CleanZeroEpsilon ? 0 : value;

    public static Envelope ExpandedEnvelope(Geometry geometry, double distance)
    {
        var envelope = new Envelope(geometry.EnvelopeInternal);
        envelope.ExpandBy(distance);
        return envelope;
    }

    public static List<Polygon> CollectPolygons(Geometry geometry)
    {
        var result = new List<Polygon>();
        CollectPolygonsCore(geometry, result);
        return result;
    }

    private static void CollectPolygonsCore(Geometry geometry, List<Polygon> result)
    {
        if (geometry is Polygon polygon)
        {
            if (!polygon.IsEmpty) result.Add(polygon);
        }
        else if (geometry is GeometryCollection collection)
        {
            for (var i = 0; i < collection.NumGeometries; i++)
                CollectPolygonsCore(collection.GetGeometryN(i), result);
        }
    }

    public static IEnumerable<LineString> CollectLines(Geometry geometry)
    {
        if (geometry is LineString line)
        {
            yield return line;
            yield break;
        }
        if (geometry is GeometryCollection)
        {
            for (var i = 0; i < geometry.NumGeometries; i++)
                foreach (var child in CollectLines(geometry.GetGeometryN(i)))
                    yield return child;
        }
    }

    /// <summary>
    /// Tests whether every vertex and edge midpoint of <paramref name="source"/> lies within
    /// <paramref name="tolerance"/> of <paramref name="target"/>.
    /// </summary>
    public static bool AreVerticesAndMidpointsWithinDistance(
        Coordinate[] source,
        Coordinate[] target,
        double tolerance,
        bool isClosedRing)
    {
        var minLength = isClosedRing ? 4 : 2;
        if (source.Length < minLength || target.Length < minLength) return false;
        var tolSq = tolerance * tolerance;
        STRtree<int>? segmentTree = null;
        if (target.Length > 33)
        {
            segmentTree = new STRtree<int>();
            for (var seg = 0; seg < target.Length - 1; seg++)
                segmentTree.Insert(new Envelope(target[seg], target[seg + 1]), seg);
            segmentTree.Build();
        }
        var vertexLimit = isClosedRing ? source.Length - 1 : source.Length;
        for (var i = 0; i < vertexLimit; i++)
        {
            var p = source[i];
            if (!IsPointWithinSegments(p.X, p.Y, target, segmentTree, tolerance, tolSq)) return false;
            if (i + 1 < source.Length)
            {
                var q = source[i + 1];
                if (!IsPointWithinSegments((p.X + q.X) * 0.5, (p.Y + q.Y) * 0.5, target, segmentTree, tolerance, tolSq))
                    return false;
            }
        }
        return true;
    }

    public static bool IsPointWithinSegments(
        double px,
        double py,
        Coordinate[] polyline,
        STRtree<int>? segmentTree,
        double tolerance,
        double tolSq)
    {
        if (segmentTree is not null)
        {
            foreach (var seg in segmentTree.Query(new Envelope(px - tolerance, px + tolerance, py - tolerance, py + tolerance)))
                if (PointToSegmentDistanceSquared(px, py, polyline[seg], polyline[seg + 1]) <= tolSq) return true;
            return false;
        }
        for (var seg = 0; seg < polyline.Length - 1; seg++)
            if (PointToSegmentDistanceSquared(px, py, polyline[seg], polyline[seg + 1]) <= tolSq) return true;
        return false;
    }
}
