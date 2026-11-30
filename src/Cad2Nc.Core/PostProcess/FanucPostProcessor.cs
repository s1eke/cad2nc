namespace Cad2Nc.Core;

/// <summary>
/// Generic metric absolute Fanuc post-processor with modal feeds and standard G21/G17/G90/G94 setup.
/// </summary>
public sealed class FanucPostProcessor : INcPostProcessor
{
    public static FanucPostProcessor Instance { get; } = new();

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
        public override MachineProfile Profile => MachineProfile.LegacyFanuc;
        protected override bool MachineCodeIncludesComments => true;

        public override string FormatForMachine(string code, bool windowsLineEndings = true)
        {
            ArgumentNullException.ThrowIfNull(code);
            return code;
        }

        protected override void EmitHeader(NcEmitContext context)
        {
            var config = context.Program.Config;
            var tool = config.Tool;
            var machining = config.Machining;
            var machine = config.Machine;

            context.EmitComment("(CAD2NC PRE-COMPENSATED TOOL-CENTRE ROUTES)");
            context.EmitComment("(VERIFY PREVIEW, ZERO, DEPTH AND WORKHOLDING BEFORE RUNNING)");
            context.EmitLine("G21 G17 G90 G94");
            context.EmitLine("G40 G49 G80");
            context.EmitLine("G54");
            context.EmitLine("M05");
            context.EmitLine($"T{tool.ToolNumber.ToString(Invariant)}{(machine.ToolChange == ToolChangeMode.ToolWithM06 ? " M06" : "")}");
            context.EmitLine($"S{machining.SpindleSpeed.ToString(Invariant)} {(tool.SpindleDirection == SpindleDirection.Clockwise ? "M03" : "M04")}");
            var zLine = context.EmitLine($"G00 G43 H{tool.LengthOffset.ToString(Invariant)} Z{context.Program.SafeZText}");
            context.RecordRapid(null, null, machining.SafeZ, zLine);
        }

        protected override void EmitRapidToStart(NcEmitContext context, Point2 start, double safeZ, string safeZText)
        {
            var zLine = context.EmitLine($"G00 Z{safeZText}");
            context.RecordRapid(null, null, safeZ, zLine);
            var xyLine = context.EmitLine($"G00 X{NcProgramPreparation.Axis(start.X)} Y{NcProgramPreparation.Axis(start.Y)}");
            context.RecordRapid(start.X, start.Y, null, xyLine);
        }

        protected override void EmitRampStep(NcEmitContext context, Point2 point, double stepZ, int rampIndex, string rampFeedText, double rampFeedValue)
        {
            var feed = rampIndex == 0 ? " F" + rampFeedText : "";
            var line = context.EmitLine($"G01 X{NcProgramPreparation.Axis(point.X)} Y{NcProgramPreparation.Axis(point.Y)} Z{NcProgramPreparation.Axis(stepZ)}{feed}");
            context.RecordLinear(point.X, point.Y, stepZ, rampFeedValue, line);
        }

        protected override void EmitCuttingMove(NcEmitContext context, Point2 point, double depthZ, int pointIndex, string cuttingFeedText, double cuttingFeedValue)
        {
            var feed = pointIndex == 0 ? " F" + cuttingFeedText : "";
            var line = context.EmitLine($"G01 X{NcProgramPreparation.Axis(point.X)} Y{NcProgramPreparation.Axis(point.Y)}{feed}");
            context.RecordLinear(point.X, point.Y, null, cuttingFeedValue, line);
        }

        protected override void EmitRetract(NcEmitContext context, double safeZ, string safeZText)
        {
            var line = context.EmitLine($"G00 Z{safeZText}");
            context.RecordRapid(null, null, safeZ, line);
        }

        protected override void EmitParking(NcEmitContext context, double parkX, double parkY, double parkZ)
        {
            var zLine = context.EmitLine($"G00 Z{NcProgramPreparation.Axis(parkZ)}");
            context.RecordRapid(null, null, parkZ, zLine);
            var xyLine = context.EmitLine($"G00 X{NcProgramPreparation.Axis(parkX)} Y{NcProgramPreparation.Axis(parkY)}");
            context.RecordRapid(parkX, parkY, null, xyLine);
        }

        protected override void EmitControllerTrailer(NcEmitContext context)
        {
            context.EmitLine("G49");
        }
    }
}
