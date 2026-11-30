namespace Cad2Nc.Core;

/// <summary>
/// Structured output of NC post-processing containing preview-annotated code,
/// controller-native machine code (without preview-only comments for LNC), and
/// a playback program constructed directly from the planned routes and passes.
/// </summary>
public sealed record GeneratedNcProgram(
    string Code,
    string MachineCode,
    NcPlaybackProgram Playback);

/// <summary>
/// Controller-specific post-processor that translates a validated <see cref="ToolpathPlan"/>
/// into G-code and structured playback data.
/// </summary>
public interface INcPostProcessor
{
    MachineProfile Profile { get; }
    string Generate(ToolpathPlan plan, ConversionConfig config, int programNumber = 1);
    GeneratedNcProgram GenerateProgram(ToolpathPlan plan, ConversionConfig config, int programNumber = 1, bool windowsLineEndings = true);
    string FormatForMachine(string code, bool windowsLineEndings = true);
}

public static class NcPostProcessorFactory
{
    public static INcPostProcessor Create(MachineProfile profile) => profile switch
    {
        MachineProfile.LegacyFanuc => FanucPostProcessor.Instance,
        MachineProfile.LncRouter => LncPostProcessor.Instance,
        _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "不支持的机床配置。")
    };
}
