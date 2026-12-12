using Cad2Nc.Core;

namespace Cad2Nc.Tests;

public sealed class MidpointTests
{
    [Theory]
    [InlineData(4, 1)]
    [InlineData(7, 0.0125)]
    [InlineData(64, 17.123)]
    [InlineData(257, 123456.123)]
    public void ReusingQuantizedSegmentsMatchesExplicitRotatedRoutes(int count, double radius)
    {
        var ring = Enumerable.Range(0, count).Select(i =>
            new Point2(radius * Math.Cos(i * Math.Tau / count), radius * Math.Sin(i * Math.Tau / count))).ToList();
        ring.Add(ring[0]);
        Assert.True(RouteGeometryHelper.TryQuantizeClosedRoute(ring, out var route));
        var points = new Point2[count + 2];
        var lengths = new double[count + 1];
        for (var i = 0; i < count; i++)
        {
            var midpoint = new Point2((ring[i].X + ring[i + 1].X) / 2, (ring[i].Y + ring[i + 1].Y) / 2);
            var explicitRoute = new List<Point2> { midpoint };
            for (var j = 1; j <= count; j++) explicitRoute.Add(ring[(i + j) % count]);
            explicitRoute.Add(midpoint);
            if (!RouteGeometryHelper.TryQuantizeClosedRoute(explicitRoute, out var rotated)) continue;

            foreach (var distance in new[] { 0, 0.0001, 1.5, rotated.SegmentLengths[0], rotated.Perimeter,
                rotated.Perimeter + .0001, rotated.Perimeter * 3.123 })
            {
                Assert.True(RouteGeometryHelper.TryAdvanceAlongQuantizedRoute(rotated, 0, distance, out var expected, out var moved));
                Assert.True(RouteGeometryHelper.TryAdvanceFromMidpoint(route, i, RouteGeometryHelper.Quantize(midpoint),
                    distance, points, lengths, out var actual, out var actualMoved));
                Assert.Equal(expected, actual);
                Assert.Equal(moved, actualMoved);
            }
            Assert.Equal(rotated.Points.ToArray(), points);
            Assert.Equal(rotated.SegmentLengths.ToArray(), lengths);
        }
    }
}
