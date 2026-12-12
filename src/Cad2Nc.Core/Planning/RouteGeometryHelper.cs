using System.Collections.Immutable;
using NetTopologySuite.Geometries;

namespace Cad2Nc.Core;

/// <summary>
/// Small, shared operations for the quantized closed routes emitted to NC.
/// Keeping these operations in Core makes planner safety-point decisions agree
/// with the coordinates and ramp end points that an NC writer will actually use.
/// </summary>
internal static class RouteGeometryHelper
{
    internal const double AxisResolution = GeometryTolerances.AxisResolution;
    private static readonly GeometryFactory Factory = new();

    internal readonly record struct QuantizedRoute(
        ImmutableArray<Point2> Points,
        ImmutableArray<double> SegmentLengths,
        double Perimeter);

    internal readonly record struct RoutePosition(Point2 Point, int NextSegmentIndex);

    /// <summary>Rounds exactly as the NC axis formatter (including negative zero cleanup).</summary>
    internal static double Quantize(double value) => GeometryMath.QuantizeAxis(value);

    internal static Point2 Quantize(Point2 point) => GeometryMath.QuantizeAxis(point);

    /// <summary>
    /// Quantizes an explicit closed route and rejects zero-length segments or a
    /// route which is no longer a valid positive-area polygon after rounding.
    /// The returned points retain the explicit closing point.
    /// </summary>
    internal static bool TryQuantizeClosedRoute(IReadOnlyList<Point2> route, out QuantizedRoute quantized)
    {
        quantized = default;
        if (route is null || route.Count < 4 || route[0] != route[^1]) return false;
        var pointBuilder = ImmutableArray.CreateBuilder<Point2>(route.Count);
        for (var i = 0; i < route.Count; i++)
        {
            var q = Quantize(route[i]);
            if (!double.IsFinite(q.X) || !double.IsFinite(q.Y)) return false;
            pointBuilder.Add(q);
        }
        var points = pointBuilder.MoveToImmutable();
        if (points[0] != points[^1]) return false;
        var lengths = ImmutableArray.CreateBuilder<double>(points.Length - 1);
        var perimeter = 0d;
        for (var index = 0; index < points.Length - 1; index++)
        {
            var length = Distance(points[index], points[index + 1]);
            if (!double.IsFinite(length) || length <= 0) return false;
            lengths.Add(length);
            perimeter += length;
        }
        if (!double.IsFinite(perimeter) || perimeter <= 0) return false;
        var result = new QuantizedRoute(points, lengths.MoveToImmutable(), perimeter);
        // Quantization can introduce a crossing, collapse a lobe, or turn a
        // very small loop into a zero-area ring even when every individual
        // segment remains non-zero. Such a route cannot be emitted safely.
        try
        {
            var coordinates = new Coordinate[points.Length];
            for (var i = 0; i < points.Length; i++)
                coordinates[i] = new Coordinate(points[i].X, points[i].Y);
            var ring = Factory.CreateLinearRing(coordinates);
            var polygon = Factory.CreatePolygon(ring);
            if (polygon.IsEmpty || polygon.Area <= 0 || !polygon.IsValid) return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (TopologyException)
        {
            return false;
        }
        quantized = result;
        return true;
    }

    internal static bool TryAdvanceAlongClosedRoute(IReadOnlyList<Point2> route, double distance,
        out RoutePosition position)
        => TryAdvanceAlongClosedRoute(route, distance, out position, out _);

    internal static bool TryAdvanceAlongClosedRoute(IReadOnlyList<Point2> route, double distance,
        out RoutePosition position, out bool hasEffectiveMovement)
    {
        position = default;
        hasEffectiveMovement = false;
        if (!double.IsFinite(distance) || distance < 0 ||
            !TryQuantizeClosedRoute(route, out var quantized)) return false;
        return TryAdvanceAlongQuantizedRoute(quantized, 0, distance, out position, out hasEffectiveMovement);
    }

    internal static bool TryAdvanceAlongQuantizedRoute(QuantizedRoute quantized, int startVertexIndex,
        double distance, out RoutePosition position, out bool hasEffectiveMovement)
        => TryAdvance(quantized.Points.AsSpan(), quantized.SegmentLengths.AsSpan(), quantized.Perimeter,
            startVertexIndex, distance, out position, out hasEffectiveMovement);

    /// <summary>Score a split edge with reusable buffers. The caller validates the winning ring before use.</summary>
    internal static bool TryAdvanceFromMidpoint(QuantizedRoute route, int edge, Point2 midpoint,
        double distance, Span<Point2> points, Span<double> lengths, out RoutePosition position, out bool hasMovement)
    {
        var count = route.SegmentLengths.Length;
        var vertices = route.Points.AsSpan(0, count);
        points[0] = points[count + 1] = midpoint;
        vertices[(edge + 1)..].CopyTo(points[1..]);
        vertices[..(edge + 1)].CopyTo(points[(count - edge)..]);

        var original = route.SegmentLengths.AsSpan();
        lengths[0] = Distance(midpoint, points[1]);
        original[(edge + 1)..].CopyTo(lengths[1..]);
        original[..edge].CopyTo(lengths[(count - edge)..]);
        lengths[count] = Distance(points[count], midpoint);

        // Keep the exact summation order of the rotated ring, including wraparound.
        var perimeter = 0d;
        foreach (var length in lengths) perimeter += length;
        return TryAdvance(points, lengths, perimeter, 0, distance, out position, out hasMovement);
    }

    private static bool TryAdvance(ReadOnlySpan<Point2> points, ReadOnlySpan<double> lengths, double perimeter,
        int startVertexIndex, double distance, out RoutePosition position, out bool hasEffectiveMovement)
    {
        position = default;
        hasEffectiveMovement = false;
        if (!double.IsFinite(distance) || distance < 0 || points.IsEmpty || lengths.IsEmpty) return false;
        var segmentCount = lengths.Length;
        if ((uint)startVertexIndex >= (uint)segmentCount) return false;
        if (!double.IsFinite(perimeter) || perimeter <= 0) return false;
        var remaining = distance % perimeter;
        var tolerance = Math.Max(1e-12, perimeter * 1e-12);
        var startPoint = points[startVertexIndex];
        // A complete lap necessarily emitted at least one non-zero segment,
        // even when the final endpoint wraps back to the entry point.
        hasEffectiveMovement = distance > tolerance && distance >= perimeter - tolerance;
        if (remaining <= tolerance || perimeter - remaining <= tolerance)
        {
            position = new(startPoint, startVertexIndex);
            return true;
        }

        for (var offset = 0; offset < segmentCount; offset++)
        {
            var edge = (startVertexIndex + offset) % segmentCount;
            var length = lengths[edge];
            if (remaining <= length + tolerance)
            {
                var fraction = Math.Clamp(remaining / length, 0, 1);
                var a = points[edge];
                var b = points[edge + 1];
                var point = fraction >= 1 - tolerance
                    ? b
                    : Quantize(new Point2(a.X + (b.X - a.X) * fraction,
                        a.Y + (b.Y - a.Y) * fraction));
                position = new(point, (edge + 1) % segmentCount);
                // An almost complete lap can round back to the entry point.
                hasEffectiveMovement |= offset > 0 || point != startPoint;
                return true;
            }
            remaining -= length;
        }

        position = new(startPoint, startVertexIndex);
        return true;
    }

    internal static double Distance(Point2 a, Point2 b) => GeometryMath.Distance(a, b);
}
