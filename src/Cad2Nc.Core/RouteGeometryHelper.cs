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
    internal const double AxisResolution = 0.001;
    private static readonly GeometryFactory Factory = new();

    internal readonly record struct QuantizedRoute(
        ImmutableArray<Point2> Points,
        ImmutableArray<double> SegmentLengths,
        double Perimeter);

    internal readonly record struct RoutePosition(Point2 Point, int NextSegmentIndex);

    /// <summary>Rounds exactly as the NC axis formatter (including negative zero cleanup).</summary>
    internal static double Quantize(double value)
    {
        if (!double.IsFinite(value)) return value;
        if (Math.Abs(value) < AxisResolution / 2) return 0;
        return Math.Round(value, 3, MidpointRounding.AwayFromZero);
    }

    internal static Point2 Quantize(Point2 point) => new(Quantize(point.X), Quantize(point.Y));

    /// <summary>
    /// Quantizes an explicit closed route and rejects zero-length segments or a
    /// route which is no longer a valid positive-area polygon after rounding.
    /// The returned points retain the explicit closing point.  Keeping this
    /// validity check here makes planner candidate filtering agree with the
    /// NC writer's final preflight, which emits the same 0.001 mm coordinates.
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
        // segment remains non-zero.  Such a route cannot be emitted safely.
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
            // NTS can reject malformed/overflowing rings at construction time.
            // Treat those the same as any other quantized candidate that cannot
            // be emitted; callers can then apply their documented fallback.
            return false;
        }
        catch (TopologyException)
        {
            // Robustness failures are data-level invalidity here, not a reason
            // to abort an otherwise independent candidate evaluation.
            return false;
        }
        quantized = result;
        return true;
    }

    /// <summary>
    /// Finds the point reached after travelling a distance along a quantized,
    /// repeatedly closed route. Distances beyond one lap wrap deterministically.
    /// </summary>
    internal static bool TryAdvanceAlongClosedRoute(IReadOnlyList<Point2> route, double distance,
        out RoutePosition position)
        => TryAdvanceAlongClosedRoute(route, distance, out position, out _);

    /// <summary>
    /// Finds the same endpoint as <see cref="TryAdvanceAlongClosedRoute(IReadOnlyList{Point2},double,out RoutePosition)"/>
    /// and reports whether the quantized ramp contains at least one effective XY
    /// move.  A positive geometric distance can still round to the entry point
    /// when it is shorter than the output coordinate quantum; callers must not
    /// claim such a ramp is usable.
    /// </summary>
    internal static bool TryAdvanceAlongClosedRoute(IReadOnlyList<Point2> route, double distance,
        out RoutePosition position, out bool hasEffectiveMovement)
    {
        position = default;
        hasEffectiveMovement = false;
        if (!double.IsFinite(distance) || distance < 0 ||
            !TryQuantizeClosedRoute(route, out var quantized)) return false;
        return TryAdvanceAlongQuantizedRoute(quantized, 0, distance, out position, out hasEffectiveMovement);
    }

    /// <summary>
    /// Advances along an already-validated quantized closed route starting at
    /// <paramref name="startVertexIndex"/> without re-validating polygon topology.
    /// </summary>
    internal static bool TryAdvanceAlongQuantizedRoute(QuantizedRoute quantized, int startVertexIndex,
        double distance, out RoutePosition position, out bool hasEffectiveMovement)
    {
        position = default;
        hasEffectiveMovement = false;
        if (!double.IsFinite(distance) || distance < 0 ||
            quantized.Points.IsDefaultOrEmpty || quantized.SegmentLengths.IsDefaultOrEmpty) return false;
        var segmentCount = quantized.SegmentLengths.Length;
        if ((uint)startVertexIndex >= (uint)segmentCount) return false;

        var perimeter = quantized.Perimeter;
        if (!double.IsFinite(perimeter) || perimeter <= 0) return false;
        var remaining = distance % perimeter;
        var tolerance = Math.Max(1e-12, perimeter * 1e-12);
        var startPoint = quantized.Points[startVertexIndex];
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
            var length = quantized.SegmentLengths[edge];
            if (remaining <= length + tolerance)
            {
                var fraction = Math.Clamp(remaining / length, 0, 1);
                var a = quantized.Points[edge];
                var b = quantized.Points[edge + 1];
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

        // Floating-point accumulation can leave a residual smaller than the
        // final tolerance. In that case the mathematically closed endpoint is
        // the start point, which is also what the NC writer emits.
        position = new(startPoint, startVertexIndex);
        return true;
    }

    internal static double Distance(Point2 a, Point2 b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
}
