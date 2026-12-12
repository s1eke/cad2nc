using Cad2Nc.App.Controls;

namespace Cad2Nc.Tests;

public sealed class SceneGeometryTests
{
    [Fact]
    public void ViewportRejectsOnlyEntirelyOutsideBoundsAndKeepsEdgeContactsAtLargeOffsets()
    {
        const double offset = 1e9;
        var path = CachedPath.Create(new("A", [new(offset, offset), new(offset + 100, offset + .001)], ScenePathKind.Toolpath));
        Assert.True(path.Intersects(new(offset + 50, offset), new(offset + 55, offset + 1)));
        Assert.True(path.Intersects(new(offset + 100, offset + .001), new(offset + 200, offset + 1)));
        Assert.False(path.Intersects(new(offset, offset + .002), new(offset + 200, offset + 1)));
        Assert.False(CachedPath.Create(new("empty", [], ScenePathKind.Source)).Intersects(new(-1, -1), new(1, 1)));
    }

    [Fact]
    public void SheetAndPartAreIndependentEvenWhenIdsContainSeparators()
    {
        var path = new ScenePath("part:1", [new(0, 0), new(4, 7)], ScenePathKind.Toolpath, SheetId: "sheet:2");
        Assert.Equal(new ContourPickedEventArgs("part:1", true, "sheet:2"), path.Pick(true));
        Assert.True(path.IsFocused(new HashSet<string> { "sheet:2" }));
        Assert.True(path.IsFocused(new HashSet<string> { "part:1" }));
        Assert.False(path.IsFocused(new HashSet<string> { "sheet:1" }));
        Assert.True(CachedPath.Create(path).IsCutting);
        Assert.False(CachedPath.Create(path with { Kind = ScenePathKind.Rapid }).IsCutting);
    }
}
