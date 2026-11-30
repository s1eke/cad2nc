using System.Globalization;

namespace Cad2Nc.Core;

/// <summary>
/// Template-method base class for controller-specific NC post-processors.
/// Subclasses supply only their dialect-specific blocks without inline profile branching.
/// </summary>
internal abstract class NcPostProcessorBase : INcPostProcessor
{
    protected static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public abstract MachineProfile Profile { get; }
    protected abstract bool MachineCodeIncludesComments { get; }

    public string Generate(ToolpathPlan plan, ConversionConfig config, int programNumber = 1)
    {
        var prepared = NcProgramPreparation.Prepare(plan, config, programNumber);
        var context = new NcEmitContext(prepared, includePreviewComments: true, windowsLineEndings: false, recorder: null);
        EmitProgram(context);
        return context.BuildText();
    }

    public GeneratedNcProgram GenerateProgram(ToolpathPlan plan, ConversionConfig config, int programNumber = 1, bool windowsLineEndings = true)
    {
        var prepared = NcProgramPreparation.Prepare(plan, config, programNumber);

        // Emit controller-native machine code directly (for LNC: no comment injection/stripping)
        // and build playback directly from the structured operations and exact emitted moves.
        var machineContext = new NcEmitContext(
            prepared,
            includePreviewComments: MachineCodeIncludesComments,
            windowsLineEndings: MachineCodeIncludesComments ? false : windowsLineEndings,
            recorder: new NcPlaybackRecorder());
        EmitProgram(machineContext);
        var machineCode = machineContext.BuildText();
        var playback = machineContext.BuildPlayback()!;

        string previewCode;
        if (MachineCodeIncludesComments)
        {
            previewCode = machineCode;
        }
        else
        {
            var previewContext = new NcEmitContext(prepared, includePreviewComments: true, windowsLineEndings: false, recorder: null);
            EmitProgram(previewContext);
            previewCode = previewContext.BuildText();
        }

        return new GeneratedNcProgram(previewCode, machineCode, playback);
    }

    public abstract string FormatForMachine(string code, bool windowsLineEndings = true);

    protected void EmitProgram(NcEmitContext context)
    {
        var prepared = context.Program;
        var config = prepared.Config;
        var machine = config.Machine;
        var machining = config.Machining;

        if (machine.UseProgramEnvelope)
        {
            context.EmitLine("%");
            context.EmitLine("O" + prepared.ProgramNumber.ToString("D4", Invariant));
        }

        EmitHeader(context);
        context.EmitComment($"(CUT ORDER: {(machining.PrioritizePartStability ? "DEPTH-MAJOR" : "PATH-MAJOR")})");
        context.EmitComment($"(LEAVE SKIN: {machining.LeaveSkin.ToString("0.###", Invariant)} MM)");

        foreach (var op in prepared.Operations)
            EmitOperation(context, op);

        context.EmitLine("M05");
        if (machine.ParkAtEnd)
            EmitParking(context, machine.ParkX, machine.ParkY, machine.ParkZ);
        EmitControllerTrailer(context);
        if (machine.EmitM17) context.EmitLine("M17");
        context.EmitLine("M30");
        if (machine.UseProgramEnvelope) context.EmitLine("%");
    }

    private void EmitOperation(NcEmitContext context, NcPlannedOperation op)
    {
        var prepared = context.Program;
        var machining = prepared.Config.Machining;

        context.BeginOperation(op.PathIndex + 1, op.PassIndex + 1, op.PassCount, op.PathLabel);
        context.EmitComment($"(PATH {(op.PathIndex + 1).ToString(Invariant)} PASS {(op.PassIndex + 1).ToString(Invariant)}/{op.PassCount.ToString(Invariant)}: {op.PathLabel})");

        EmitRapidToStart(context, op.Route.Start, machining.SafeZ, prepared.SafeZText);

        if (machining.EntryMode == EntryMode.Ramp)
        {
            var plungeLine = context.EmitLine($"G01 Z{NcProgramPreparation.Axis(op.EntryZ)} F{prepared.PlungeFeedText}");
            context.RecordLinear(null, null, op.EntryZ, prepared.PlungeFeedValue, plungeLine);
            for (var rampIndex = 0; rampIndex < op.Route.Ramp.Count; rampIndex++)
            {
                var step = op.Route.Ramp[rampIndex];
                var stepZ = rampIndex == op.Route.Ramp.Count - 1
                    ? op.DepthZ
                    : op.EntryZ + (op.DepthZ - op.EntryZ) * step.Fraction;
                EmitRampStep(context, step.Point, stepZ, rampIndex, prepared.RampFeedText, prepared.RampFeedValue);
            }
        }
        else
        {
            var plungeLine = context.EmitLine($"G01 Z{NcProgramPreparation.Axis(op.DepthZ)} F{prepared.PlungeFeedText}");
            context.RecordLinear(null, null, op.DepthZ, prepared.PlungeFeedValue, plungeLine);
        }

        for (var pointIndex = 0; pointIndex < op.Route.Finish.Count; pointIndex++)
        {
            var point = op.Route.Finish[pointIndex];
            EmitCuttingMove(context, point, op.DepthZ, pointIndex, prepared.CuttingFeedText, prepared.CuttingFeedValue);
        }

        EmitRetract(context, machining.SafeZ, prepared.SafeZText);
    }

    protected abstract void EmitHeader(NcEmitContext context);
    protected abstract void EmitRapidToStart(NcEmitContext context, Point2 start, double safeZ, string safeZText);
    protected abstract void EmitRampStep(NcEmitContext context, Point2 point, double stepZ, int rampIndex, string rampFeedText, double rampFeedValue);
    protected abstract void EmitCuttingMove(NcEmitContext context, Point2 point, double depthZ, int pointIndex, string cuttingFeedText, double cuttingFeedValue);
    protected abstract void EmitRetract(NcEmitContext context, double safeZ, string safeZText);
    protected abstract void EmitParking(NcEmitContext context, double parkX, double parkY, double parkZ);
    protected abstract void EmitControllerTrailer(NcEmitContext context);
}
