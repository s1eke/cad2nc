namespace Cad2Nc.Core;

/// <summary>
/// Shared safety limits for reading and playing back NC programs,
/// eliminating circular references between <see cref="NcDocumentReader"/> and <see cref="NcPlaybackParser"/>.
/// </summary>
internal static class NcPlaybackLimits
{
    public const int MaxBytes = 32 * 1024 * 1024;
    public const int MaxLines = 1_000_000;
    public const int MaxGeneratedLines = 3_000_000;
    public const int MaxMotions = 1_000_000;
    public const int MaxGeneratedMotions = 2_000_000;
    public const int MaxPreviewPoints = 2_000_000;
    public const int MaxWordsPerBlock = 256;
    public const int MaxParameterValues = 10_000;
    public const double RapidFeedRate = 10_000;
}
