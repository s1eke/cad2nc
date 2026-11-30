namespace Cad2Nc.Core;

/// <summary>
/// Shared geometric, topological, and NC numeric constants used across Core layers.
/// </summary>
internal static class GeometryTolerances
{
    public const int MaxDepthPasses = 1_000;
    public const double AxisResolution = 0.001;
    public const double HalfAxisResolution = AxisResolution / 2;
    public const double MicroSegmentThreshold = AxisResolution + 1e-6;
    public const double CleanZeroEpsilon = 5e-12;
    public const double OffsetZeroEpsilon = 1e-12;
    public const double SheetEdgeTolerance = 1e-4;
    public const double DuplicateRingTolerance = 1e-7;
    public const double DuplicateRingCellSize = 1e-4;
    public const double BacktrackToleranceSquared = 1e-18;
    public const double CurvePrecisionCap = 0.01;
    public const double OverlappingSheetAreaEpsilon = 1e-9;
    public const double MaxAxisMagnitude = 1_000_000;
    public const double MaxFeedRate = 1_000_000;
}
