namespace Cad2Nc.App.Controls;

public readonly record struct ScenePoint(double X, double Y);
public enum ScenePathKind { Source, Stock, Finished, Rapid, Toolpath }
public sealed record ScenePath(string Id, IReadOnlyList<ScenePoint> Points, ScenePathKind Kind,
    bool IsMachined = true, int Order = 0, bool HitTestInterior = false, string? SheetId = null)
{
    public ContourPickedEventArgs Pick(bool extend) => new(Id, extend, SheetId);
    public bool IsFocused(IReadOnlySet<string> ids) =>
        ids.Contains(Id) || (SheetId is not null && Kind == ScenePathKind.Toolpath && ids.Contains(SheetId));
}
public sealed record ContourPickedEventArgs(string Id, bool ExtendSelection, string? SheetId = null);
public sealed record CanvasViewport(double CenterX, double CenterY, double Scale);

/// <summary>World-coordinate bounds shared by fitting, culling and hit testing.</summary>
internal readonly record struct CachedPath(ScenePath Path, double MinX, double MinY, double MaxX, double MaxY, bool HasBounds)
{
    public bool IsCutting => HasBounds && Path.Kind == ScenePathKind.Toolpath;

    public bool Intersects(ScenePoint lower, ScenePoint upper) => HasBounds &&
        MaxX >= lower.X && MinX <= upper.X && MaxY >= lower.Y && MinY <= upper.Y;

    public static CachedPath Create(ScenePath path)
    {
        var points = path.Points;
        if (points.Count == 0) return new(path, 0, 0, 0, 0, false);

        var minX = points[0].X;
        var maxX = minX;
        var minY = points[0].Y;
        var maxY = minY;
        for (var j = 1; j < points.Count; j++)
        {
            var pt = points[j];
            if (pt.X < minX) minX = pt.X;
            if (pt.X > maxX) maxX = pt.X;
            if (pt.Y < minY) minY = pt.Y;
            if (pt.Y > maxY) maxY = pt.Y;
        }
        return new(path, minX, minY, maxX, maxY, true);
    }
}
