namespace Cad2Nc.Core;

/// <summary>
/// Shared axis-aligned stock sheet geometry checks used by both import classification and planning.
/// </summary>
internal static class SheetGeometry
{
    public static readonly (double Width, double Height)[] StandardSheetSizes =
    [
        (1220, 2440),
        (1220, 2745),
        (1220, 2800),
        (1830, 2440),
        (1220, 1830),
    ];

    public static bool IsSheetRectangle(Contour contour)
    {
        var polygon = contour.Geometry;
        var bounds = contour.Bounds;
        if (polygon.NumInteriorRings != 0 || bounds.Width <= 0 || bounds.Height <= 0) return false;
        // Every edge must lie on an envelope side, rather than merely being orthogonal:
        // an almost-rectangular notched polygon is not a trustworthy stock reference.
        // 1e-4 mm (0.1 micron) tolerates large-coordinate floating-point noise while
        // still strictly rejecting real notches and non-rectangular boundaries.
        const double tolerance = GeometryTolerances.SheetEdgeTolerance;
        static bool On(double coordinate, double boundary) => Math.Abs(coordinate - boundary) <= tolerance;
        var points = contour.Points;
        for (var i = 0; i < points.Length - 1; i++)
        {
            var a = points[i];
            var b = points[i + 1];
            var onBoundary =
                On(a.X, bounds.MinX) && On(b.X, bounds.MinX) ||
                On(a.X, bounds.MaxX) && On(b.X, bounds.MaxX) ||
                On(a.Y, bounds.MinY) && On(b.Y, bounds.MinY) ||
                On(a.Y, bounds.MaxY) && On(b.Y, bounds.MaxY);
            if (!onBoundary) return false;
        }
        return true;
    }

    public static bool MatchesDefaultSheetSize(Bounds2 bounds, double tolerance)
    {
        // Allow floating-point subtraction noise at translated CAD coordinates.
        bool Matches(double actual, double expected) => Math.Abs(actual - expected) <= tolerance + 1e-8;
        foreach (var (width, height) in StandardSheetSizes)
        {
            if (Matches(bounds.Width, width) && Matches(bounds.Height, height) ||
                Matches(bounds.Width, height) && Matches(bounds.Height, width))
                return true;
        }
        return false;
    }

    /// <summary>Only importer-designated, axis-aligned rectangular stock is selected automatically.</summary>
    public static IReadOnlyList<Contour> FindSheetCandidates(CadDocument document) => document.Contours
        .Where(c => c.IsOuterCandidate && IsSheetRectangle(c))
        .OrderBy(c => c.Id, StringComparer.Ordinal)
        .ToArray();
}
