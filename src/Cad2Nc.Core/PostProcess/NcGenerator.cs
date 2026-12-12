using System.Text;

namespace Cad2Nc.Core;

/// <summary>Machine-configured metric output for already compensated, normalized routes.</summary>
public static class NcGenerator
{
    public const int MaxBlockLength = 160;
    public const int MaxMotionBlocks = 500_000;
    public const int MaxDepthPasses = GeometryTolerances.MaxDepthPasses;

    internal static readonly Encoding StrictAscii =
        Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    public static string Generate(ToolpathPlan plan, ConversionConfig? config = null, int programNumber = 1)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var effectiveConfig = config ?? plan.Config;
        ArgumentNullException.ThrowIfNull(effectiveConfig);
        effectiveConfig.Validate();
        return NcPostProcessorFactory.Create(effectiveConfig.Machine.Profile)
            .Generate(plan, effectiveConfig, programNumber);
    }

    /// <summary>
    /// Generates structured NC output including preview code, controller-native machine code,
    /// and a directly constructed playback program without relying on comment parsing.
    /// </summary>
    public static GeneratedNcProgram GenerateProgram(ToolpathPlan plan, ConversionConfig? config = null,
        int programNumber = 1, bool windowsLineEndings = true)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var effectiveConfig = config ?? plan.Config;
        ArgumentNullException.ThrowIfNull(effectiveConfig);
        effectiveConfig.Validate();
        return NcPostProcessorFactory.Create(effectiveConfig.Machine.Profile)
            .GenerateProgram(plan, effectiveConfig, programNumber, windowsLineEndings);
    }

    /// <summary>Build and validate the shared single-board, split-board and CLI result.</summary>
    public static NcProgramResult GenerateResult(ToolpathPlan plan, CancellationToken cancellationToken = default, int programNumber = 1)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        var emitted = GenerateProgram(plan, programNumber: programNumber);
        return new NcProgramResult(plan, emitted, cancellationToken);
    }

    /// <summary>Returns the configured stock-aware depth levels followed by the exact final depth.</summary>
    public static IReadOnlyList<double> DepthPasses(ConversionConfig config) =>
        NcProgramPreparation.DepthPasses(config);

    public static bool UsesAutomaticSafetyLayering(ConversionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return false;
    }

    public static string Write(string path, ToolpathPlan plan, ConversionConfig? config = null, int programNumber = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(plan);
        var target = ValidateOutputPath(path, plan);
        var effectiveConfig = config ?? plan.Config;
        ArgumentNullException.ThrowIfNull(effectiveConfig);
        effectiveConfig.Validate();
        if (effectiveConfig != plan.Config)
            throw new ArgumentException("刀路使用了与规划不同的加工参数，请重新生成刀路。", nameof(config));
        var result = GenerateResult(plan, programNumber: programNumber);
        return AtomicFile.WriteText(target, result.MachineCode, StrictAscii);
    }

    internal static string WriteValidated(string path, ToolpathPlan plan, string code, ConversionConfig? config = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(code);
        var effectiveConfig = config ?? plan.Config;
        effectiveConfig.Validate();
        var target = ValidateOutputPath(path, plan);
        var formatted = FormatForMachine(code, effectiveConfig, windowsLineEndings: true);
        return AtomicFile.WriteText(target, formatted, StrictAscii);
    }

    internal static string ValidateOutputPath(string path, ToolpathPlan plan)
    {
        var target = Path.GetFullPath(path);
        var extension = Path.GetExtension(target);
        var sourcePath = plan.Request.Document.SourcePath;
        if (extension.Equals(".dwg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".dxf", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(sourcePath) &&
             ResolvedPath(target).Equals(ResolvedPath(sourcePath), StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("NC 输出不能覆盖源 CAD 或使用 DWG/DXF 扩展名。", nameof(path));
        return target;
    }

    /// <summary>
    /// Removes preview-only syntax and applies the line ending convention of the
    /// selected controller.
    /// </summary>
    public static string FormatForMachine(string code, ConversionConfig config, bool windowsLineEndings = true)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(config);
        return NcPostProcessorFactory.Create(config.Machine.Profile).FormatForMachine(code, windowsLineEndings);
    }

    private static string ResolvedPath(string path)
    {
        var full = Path.GetFullPath(path);
        return File.Exists(full) ? new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full : full;
    }
}
