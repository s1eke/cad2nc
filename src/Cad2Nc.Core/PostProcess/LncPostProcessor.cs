namespace Cad2Nc.Core;

/// <summary>
/// BaoYuan LNC woodworking router post-processor aligned with field-verified LNC controller dialect.
/// Emits controller-native ASCII without Fanuc parenthesis comments when generating machine output.
/// </summary>
public sealed class LncPostProcessor : INcPostProcessor
{
    // Controller-specific rapid feed words used by field-verified LNC programs.
    private const double PositioningFeed = 12_000;
    private const double RetractFeed = 9_000;

    public static LncPostProcessor Instance { get; } = new();

    private readonly Impl impl = new();

    public MachineProfile Profile => impl.Profile;

    public string Generate(ToolpathPlan plan, ConversionConfig config, int programNumber = 1) =>
        impl.Generate(plan, config, programNumber);

    public GeneratedNcProgram GenerateProgram(ToolpathPlan plan, ConversionConfig config, int programNumber = 1, bool windowsLineEndings = true) =>
        impl.GenerateProgram(plan, config, programNumber, windowsLineEndings);

    public string FormatForMachine(string code, bool windowsLineEndings = true) =>
        impl.FormatForMachine(code, windowsLineEndings);

    private sealed class Impl : NcPostProcessorBase
    {
        private static readonly string PositioningFeedText = NcProgramPreparation.Feed(PositioningFeed).Text;
        private static readonly string RetractFeedText = NcProgramPreparation.Feed(RetractFeed).Text;

        public override MachineProfile Profile => MachineProfile.LncRouter;
        protected override bool MachineCodeIncludesComments => false;

        public override string FormatForMachine(string code, bool windowsLineEndings = true)
        {
            ArgumentNullException.ThrowIfNull(code);
            var lines = code.Split('\n')
                .Where(line => !line.TrimStart().StartsWith("(", StringComparison.Ordinal))
                .Select(line => line.TrimEnd('\r'));
            return string.Join(windowsLineEndings ? "\r\n" : "\n", lines);
        }

        protected override void EmitHeader(NcEmitContext context)
        {
            var config = context.Program.Config;
            var tool = config.Tool;
            var machining = config.Machining;
            var machine = config.Machine;

            context.EmitComment("(CAD2NC PRE-COMPENSATED TOOL-CENTRE ROUTES)");
            context.EmitComment("(VERIFY PREVIEW, ZERO, DEPTH AND WORKHOLDING BEFORE RUNNING)");
            // Keep the 4-line LNC header byte-for-byte aligned with the field-verified
            // BaoYuan dialect and committed examples/lnc_sheet_mm-*.nc golden output.
            context.EmitLine("G54 G49 G90");
            context.EmitLine($"T{tool.ToolNumber.ToString(Invariant)}{(machine.ToolChange == ToolChangeMode.ToolWithM06 ? " M06" : "")}");
            context.EmitLine($"{(tool.SpindleDirection == SpindleDirection.Clockwise ? "M03" : "M04")} S{machining.SpindleSpeed.ToString(Invariant)}");
            context.EmitLine($"G43 H{tool.LengthOffset.ToString(Invariant)}");
        }

        protected override void EmitRapidToStart(NcEmitContext context, Point2 start, double safeZ, string safeZText)
        {
            var line = context.EmitLine($"G00 X{NcProgramPreparation.Axis(start.X)} Y{NcProgramPreparation.Axis(start.Y)} Z{safeZText} F{PositioningFeedText}");
            context.RecordRapid(start.X, start.Y, safeZ, line);
        }

        protected override void EmitRampStep(NcEmitContext context, Point2 point, double stepZ, int rampIndex, string rampFeedText, double rampFeedValue)
        {
            var line = context.EmitLine($"G01 X{NcProgramPreparation.Axis(point.X)} Y{NcProgramPreparation.Axis(point.Y)} Z{NcProgramPreparation.Axis(stepZ)} F{rampFeedText}");
            context.RecordLinear(point.X, point.Y, stepZ, rampFeedValue, line);
        }

        protected override void EmitCuttingMove(NcEmitContext context, Point2 point, double depthZ, int pointIndex, string cuttingFeedText, double cuttingFeedValue)
        {
            var line = context.EmitLine($"G01 X{NcProgramPreparation.Axis(point.X)} Y{NcProgramPreparation.Axis(point.Y)} Z{NcProgramPreparation.Axis(depthZ)} F{cuttingFeedText}");
            context.RecordLinear(point.X, point.Y, depthZ, cuttingFeedValue, line);
        }

        protected override void EmitRetract(NcEmitContext context, double safeZ, string safeZText)
        {
            var line = context.EmitLine($"G00 Z{safeZText} F{RetractFeedText}");
            context.RecordRapid(null, null, safeZ, line);
        }

        protected override void EmitParking(NcEmitContext context, double parkX, double parkY, double parkZ)
        {
            var zLine = context.EmitLine($"G00 Z{NcProgramPreparation.Axis(parkZ)}");
            context.RecordRapid(null, null, parkZ, zLine);
            var xyLine = context.EmitLine($"X{NcProgramPreparation.Axis(parkX)} Y{NcProgramPreparation.Axis(parkY)}");
            context.RecordRapid(parkX, parkY, null, xyLine);
            context.EmitLine("M05");
        }

        protected override void EmitControllerTrailer(NcEmitContext context)
        {
            // Keep the active tool length offset through LNC parking and its controller-specific trailer.
        }
    }
}
