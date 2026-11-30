using System.Collections.Immutable;
using System.Text;
using Cad2Nc.Core;

namespace Cad2Nc.Application;

/// <summary>Validated single-board machining generation output ready for preview, playback, and export.</summary>
public sealed record SingleMachiningOutput(
    ToolpathPlan Plan,
    string RawCode,
    string MachineCode,
    string[] Lines,
    NcPlaybackProgram Playback);

/// <summary>Unifies single-board, multi-board batch, and CLI toolpath generation and NC export.</summary>
public sealed class MachiningCoordinator
{
    private static readonly Encoding AsciiStrict =
        Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private readonly Func<PlanningRequest, CancellationToken, Task<ToolpathPlan>> planner;
    private readonly Func<string, ConversionConfig, NcPlaybackProgram> generatedParser;

    public MachiningCoordinator(
        Func<PlanningRequest, CancellationToken, Task<ToolpathPlan>>? planner = null,
        Func<string, ConversionConfig, NcPlaybackProgram>? generatedParser = null)
    {
        this.planner = planner ?? ((request, token) => Task.Run(() => ToolpathPlanner.Generate(request, token), token));
        this.generatedParser = generatedParser ?? NcPlaybackParser.ParseGenerated;
    }

    public async Task<SingleMachiningOutput> GenerateSingleAsync(
        PlanningRequest request,
        CancellationToken cancellationToken = default,
        Func<bool>? isStillCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var plan = await planner(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (isStillCurrent is not null && !isStillCurrent())
            throw new OperationCanceledException("规划请求已过期");

        if (plan.Fingerprint != request.Fingerprint || plan.Revision != request.Revision)
            throw new InvalidOperationException("规划结果与请求版本不一致");
        if (plan.Toolpaths.IsEmpty)
            throw new ToolpathGenerationException("没有生成可加工的刀路");

        return await Task.Run(() =>
        {
            var rawCode = NcGenerator.Generate(plan);
            cancellationToken.ThrowIfCancellationRequested();
            // Generated NC must pass strict validation before any code becomes exportable.
            var playback = generatedParser(rawCode, request.Config);
            var machineCode = NcGenerator.FormatForMachine(rawCode, request.Config, windowsLineEndings: true);
            var lines = SplitLines(rawCode);
            return new SingleMachiningOutput(plan, rawCode, machineCode, lines, playback);
        }, cancellationToken);
    }

    public SingleMachiningOutput GenerateSingleSync(PlanningRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var plan = ToolpathPlanner.Generate(request);
        var planErrors = plan.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (planErrors.Length > 0)
            throw new InvalidOperationException(string.Join("；", planErrors.Select(d => d.Message)));
        if (plan.Toolpaths.IsEmpty)
            throw new InvalidOperationException("没有生成可加工的刀路");

        var rawCode = NcGenerator.Generate(plan, request.Config);
        var playback = generatedParser(rawCode, request.Config);
        var machineCode = NcGenerator.FormatForMachine(rawCode, request.Config, windowsLineEndings: true);
        return new SingleMachiningOutput(plan, rawCode, machineCode, SplitLines(rawCode), playback);
    }

    public Task<BatchNcGenerationResult> GenerateBatchAsync(
        CadDocument document,
        ConversionConfig config,
        ImmutableDictionary<string, ContourSelection> selection,
        long revision = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(selection);
        return Task.Run(() => BatchNcGenerator.Generate(
            document,
            config,
            selection,
            Path.GetFileNameWithoutExtension(document.SourcePath),
            revision,
            cancellationToken), cancellationToken);
    }

    public static (string Message, ImmutableArray<Diagnostic> Errors) FormatBatchFailure(BatchNcGenerationResult batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var batchErrors = batch.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var message = batchErrors.IsEmpty
            ? "所有母板均未包含可加工的选中轮廓，请至少在一个母板内选择轮廓"
            : string.Join("；", batchErrors.Select(d => d.Message).Where(m => !string.IsNullOrWhiteSpace(m)));
        if (string.IsNullOrWhiteSpace(message))
            message = "多母板刀路生成失败，请检查母板与轮廓选择";
        if (batchErrors.IsEmpty)
            batchErrors = [new Diagnostic("batch.no_programs", message, DiagnosticSeverity.Error, RelatedField: "Contours")];
        return (message, batchErrors);
    }

    public static Task WriteSingleNcAsync(string path, ToolpathPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(plan);
        return Task.Run(() => NcGenerator.Write(path, plan), cancellationToken);
    }

    public static void WriteFormattedNc(string path, string machineCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(machineCode);
        AtomicFile.WriteText(path, machineCode, AsciiStrict);
    }

    public static Task<ImmutableArray<string>> WriteBatchNcAsync(
        string directory,
        BatchNcGenerationResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(result);
        return Task.Run(() => BatchNcGenerator.Write(directory, result), cancellationToken);
    }

    public static string[] SplitLines(string code)
    {
        if (string.IsNullOrEmpty(code)) return Array.Empty<string>();
        var raw = code.Split('\n');
        for (var i = 0; i < raw.Length; i++)
            raw[i] = raw[i].TrimEnd('\r');
        return raw;
    }
}
