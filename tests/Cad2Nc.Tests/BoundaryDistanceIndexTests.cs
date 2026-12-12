using Cad2Nc.Core;
using NetTopologySuite.Geometries;

namespace Cad2Nc.Tests;

public sealed class BoundaryDistanceIndexTests
{
    [Theory]
    [InlineData(0, 0.01)]
    [InlineData(0, 1000)]
    [InlineData(-9000000.12345, 0.02)]
    [InlineData(9999999999.125, 2)]
    public void ExpandingSearchMatchesAllBoundariesIncludingTiesAndNestedBoxes(double origin, double scale)
    {
        var factory = new GeometryFactory();
        var random = new Random(42);
        Geometry Box(double x, double y, double width, double height) =>
            factory.ToGeometry(new Envelope(origin + x * scale, origin + (x + width) * scale,
                origin + y * scale, origin + (y + height) * scale)).Boundary;
        var boundaries = new List<Geometry>
        {
            Box(-100, -100, 200, 200), Box(-5, -2, 3, 4), Box(2, -2, 3, 4),
            Box(-0.01, -90, 0.02, 180)
        };
        for (var i = 0; i < 38; i++)
            boundaries.Add(Box(8 + random.NextDouble() * 25, random.NextDouble() * 20,
                1 + random.NextDouble() * 25, 1 + random.NextDouble() * 20));
        var index = new BoundaryDistanceIndex(boundaries, default);
        for (var i = 0; i < 65; i++)
        {
            var point = i == 0 ? factory.CreatePoint(new Coordinate(origin, origin)) :
                factory.CreatePoint(new Coordinate(origin + scale * (random.NextDouble() * 180 - 90),
                    origin + scale * (random.NextDouble() * 60 - 15)));
            var excluded = i == 0 ? 3 : i % boundaries.Count;
            var nearest = boundaries.Where((_, j) => j != excluded).Min(b => b.Distance(point));
            foreach (var cap in new[] { 0, scale, nearest, double.PositiveInfinity })
                Assert.Equal(Math.Min(nearest, cap), index.NearestOther(point, excluded, cap));
        }
    }

    [Fact]
    public void CancellationStopsAnAlreadyBuiltIndex()
    {
        var factory = new GeometryFactory();
        using var cts = new CancellationTokenSource();
        var point = factory.CreatePoint(new Coordinate(0, 0));
        var index = new BoundaryDistanceIndex([point, point], cts.Token);
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => index.NearestOther(point, 0, double.PositiveInfinity));
    }
}
