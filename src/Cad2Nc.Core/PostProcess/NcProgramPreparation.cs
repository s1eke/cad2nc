using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Cad2Nc.Core;

internal sealed record NcRampStep(Point2 Point, double Fraction);

internal sealed record NcPreparedRoute(Point2 Start, IReadOnlyList<NcRampStep> Ramp, IReadOnlyList<Point2> Finish)
{
    public long BlockCount => 4L + Ramp.Count + Finish.Count;
}

internal sealed record NcPlannedOperation(
    int PathIndex,
    int PassIndex,
    int PassCount,
    Toolpath Toolpath,
    NcPreparedRoute Route,
    double DepthZ,
    double EntryZ,
    string PathLabel);

internal sealed record NcPreparedProgram(
    ConversionConfig Config,
    int ProgramNumber,
    IReadOnlyList<double> Depths,
    IReadOnlyList<NcPlannedOperation> Operations,
    string SafeZText,
    string PlungeFeedText,
    double PlungeFeedValue,
    string CuttingFeedText,
    double CuttingFeedValue,
    string RampFeedText,
    double RampFeedValue);

internal sealed class NcEmitContext
{
    private readonly StringBuilder builder = new();
    private readonly string lineEnding;
    private readonly NcPlaybackRecorder? recorder;
    private int lineCount;

    public NcPreparedProgram Program { get; }
    public bool IncludePreviewComments { get; }

    public NcEmitContext(NcPreparedProgram program, bool includePreviewComments, bool windowsLineEndings, NcPlaybackRecorder? recorder)
    {
        Program = program;
        IncludePreviewComments = includePreviewComments;
        lineEnding = windowsLineEndings ? "\r\n" : "\n";
        this.recorder = recorder;
    }

    public int EmitLine(string value)
    {
        if (value.Length > NcGenerator.MaxBlockLength)
            throw new ArgumentException($"生成的 NC 行超过 {NcGenerator.MaxBlockLength} 字符限制。");
        var index = lineCount++;
        builder.Append(value).Append(lineEnding);
        return index;
    }

    public void EmitComment(string commentLine)
    {
        if (IncludePreviewComments) EmitLine(commentLine);
    }

    public void BeginOperation(int pathNumber, int passNumber, int passCount, string pathLabel) =>
        recorder?.BeginOperation(pathNumber, passNumber, passCount, pathLabel);

    public void RecordRapid(double? x, double? y, double? z, int lineIndex) =>
        recorder?.RecordMove(NcMotionKind.Rapid, x, y, z, NcPlaybackLimits.RapidFeedRate, lineIndex);

    public void RecordLinear(double? x, double? y, double? z, double feedRate, int lineIndex) =>
        recorder?.RecordMove(NcMotionKind.Linear, x, y, z, feedRate, lineIndex);

    public string BuildText() => builder.ToString();
    public NcPlaybackProgram? BuildPlayback() => recorder?.Build();
}

/// <summary>
/// Records structured motions directly during post-processing so playback does not rely
/// on injecting and re-parsing controller-incompatible comments.
/// </summary>
internal sealed class NcPlaybackRecorder
{
    private readonly ImmutableArray<NcMotion>.Builder motions = ImmutableArray.CreateBuilder<NcMotion>();
    private double? x, y, z;
    private NcPosition? initial;
    private double elapsed;
    private int pathNumber, passNumber, passCount, operationNumber;
    private string pathLabel = "";

    public void BeginOperation(int pathNumber, int passNumber, int passCount, string pathLabel)
    {
        this.pathNumber = pathNumber;
        this.passNumber = passNumber;
        this.passCount = passCount;
        this.pathLabel = pathLabel;
        operationNumber++;
    }

    public void RecordMove(NcMotionKind kind, double? nextX, double? nextY, double? nextZ, double feedRate, int lineIndex)
    {
        var start = x is { } sx && y is { } sy && z is { } sz ? new NcPosition(sx, sy, sz) : (NcPosition?)null;
        if (nextX.HasValue) x = GeometryMath.QuantizeAxis(nextX.Value);
        if (nextY.HasValue) y = GeometryMath.QuantizeAxis(nextY.Value);
        if (nextZ.HasValue) z = GeometryMath.QuantizeAxis(nextZ.Value);
        var end = x is { } ex && y is { } ey && z is { } ez ? new NcPosition(ex, ey, ez) : (NcPosition?)null;
        if (end is null) return;
        if (start is null)
        {
            initial ??= end;
            return;
        }
        var xyDistance = double.Hypot(end.Value.X - start.Value.X, end.Value.Y - start.Value.Y);
        var distance = double.Hypot(xyDistance, end.Value.Z - start.Value.Z);
        var duration = distance / feedRate * 60;
        motions.Add(new NcMotion(start.Value, end.Value, kind, feedRate, lineIndex,
            pathNumber, passNumber, passCount, pathLabel, elapsed, duration)
        {
            OperationNumber = operationNumber,
        });
        elapsed += duration;
    }

    public NcPlaybackProgram Build()
    {
        if (operationNumber > 0)
        {
            for (var i = 0; i < motions.Count; i++)
            {
                if (motions[i].OperationNumber > 0)
                    motions[i] = motions[i] with { OperationCount = operationNumber };
            }
        }
        return new NcPlaybackProgram(motions.ToImmutable(), initial, "G54");
    }
}

/// <summary>
/// Shared NC preflight, quantization, depth-pass scheduling, and formatting helpers.
/// </summary>
internal static class NcProgramPreparation
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static NcPreparedProgram Prepare(ToolpathPlan plan, ConversionConfig config, int programNumber)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        plan.Config.Validate();
        if (plan.Toolpaths.IsDefaultOrEmpty)
            throw new ArgumentException("没有刀路，不能生成 NC。", nameof(plan));
        if (programNumber is < 1 or > 9999)
            throw new ArgumentOutOfRangeException(nameof(programNumber), "程序号应在 1 至 9999 之间。");
        if (plan.Config != config)
            throw new ArgumentException("刀路使用了与规划不同的加工参数，请重新生成刀路。", nameof(config));

        var machining = config.Machining;
        var machine = config.Machine;
        var depths = DepthPasses(config);

        long segments = 0;
        foreach (var path in plan.Toolpaths)
        {
            if (path.Points.IsDefaultOrEmpty || path.Points.Length < 4 || path.Points[0] != path.Points[^1])
                throw new ArgumentException($"刀路 {path.ContourId} 不是有效的显式闭环。", nameof(plan));
            if (!Enum.IsDefined(path.Direction) || path.Direction != machining.CutDirection)
                throw new ArgumentException($"刀路 {path.ContourId} 的走刀方向与配置不一致。", nameof(plan));
            segments += path.Points.Length - 1L;
        }
        var motionBlocks = segments * depths.Count;
        if (motionBlocks > NcGenerator.MaxMotionBlocks)
            throw new ArgumentException($"刀路需要 {motionBlocks} 个切削运动块，最多允许 {NcGenerator.MaxMotionBlocks} 个。", nameof(plan));

        // Preflight the complete output, including ramp loops and quantization, before allocating NC text.
        var preparedRoutes = new List<NcPreparedRoute>(plan.Toolpaths.Length);
        long fullMotionCount = 1 + (machine.ParkAtEnd ? 2 : 0);
        foreach (var path in plan.Toolpaths)
        {
            var route = PrepareRoute(path, config, depths.Count);
            fullMotionCount += route.BlockCount * depths.Count;
            if (fullMotionCount > NcGenerator.MaxMotionBlocks)
                throw new ArgumentException($"完整刀路（含斜坡和定位）超过 {NcGenerator.MaxMotionBlocks} 个运动块，未生成部分 NC。", nameof(plan));
            preparedRoutes.Add(route);
        }

        var safeZText = Axis(machining.SafeZ);
        var (plungeFeedText, plungeFeedValue) = Feed(machining.PlungeFeed);
        var (cuttingFeedText, cuttingFeedValue) = Feed(machining.CuttingFeed);
        var (rampFeedText, rampFeedValue) = Feed(machining.RampFeed);

        var operations = new List<NcPlannedOperation>(plan.Toolpaths.Length * depths.Count);
        void AddOperation(int index, int pass)
        {
            var path = plan.Toolpaths[index];
            var entryZ = pass == 0 ? config.SurfaceZ : depths[pass - 1];
            var label = $"{SafeComment(path.ContourId)} / {SafeComment(path.Layer)}";
            operations.Add(new(index, pass, depths.Count, path, preparedRoutes[index], depths[pass], entryZ, label));
        }

        if (machining.PrioritizePartStability)
        {
            for (var pass = 0; pass < depths.Count; pass++)
                for (var index = 0; index < plan.Toolpaths.Length; index++) AddOperation(index, pass);
        }
        else
        {
            for (var index = 0; index < plan.Toolpaths.Length; index++)
                for (var pass = 0; pass < depths.Count; pass++) AddOperation(index, pass);
        }

        return new(config, programNumber, depths, operations, safeZText,
            plungeFeedText, plungeFeedValue, cuttingFeedText, cuttingFeedValue, rampFeedText, rampFeedValue);
    }

    public static IReadOnlyList<double> DepthPasses(ConversionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        var machining = config.Machining;
        if (machining.LeaveSkin > 0)
        {
            var bottomZ = config.SurfaceZ - machining.BoardThickness;
            var skinZ = bottomZ + machining.LeaveSkin;
            if (!machining.LayeredCutting)
                return Array.AsReadOnly(new[] { skinZ, machining.CuttingDepth });

            var passes = BuildSteppedPasses(config.SurfaceZ, skinZ, machining.MaxStepDown, GeometryTolerances.MaxDepthPasses - 1, nameof(config));
            passes.Add(machining.CuttingDepth);
            return passes.AsReadOnly();
        }
        if (!machining.LayeredCutting)
            return Array.AsReadOnly(new[] { machining.CuttingDepth });

        return BuildSteppedPasses(config.SurfaceZ, machining.CuttingDepth, machining.MaxStepDown, GeometryTolerances.MaxDepthPasses, nameof(config)).AsReadOnly();
    }

    private static List<double> BuildSteppedPasses(double startZ, double targetZ, double maxStepDown, int maxPasses, string paramName)
    {
        var distance = Math.Abs(startZ - targetZ);
        var count = Math.Ceiling(distance / maxStepDown - 1e-12);
        if (!double.IsFinite(count) || count > maxPasses)
            throw new ArgumentException($"分层数量超过 {GeometryTolerances.MaxDepthPasses} 层上限。", paramName);
        var result = new List<double>((int)Math.Max(1, count));
        var direction = targetZ < startZ ? -1 : 1;
        var fullSteps = (int)Math.Floor(distance / maxStepDown + 1e-12);
        for (var i = 1; i <= fullSteps; i++)
            result.Add(startZ + direction * maxStepDown * i);
        if (result.Count == 0 || Math.Abs(result[^1] - targetZ) > Math.Max(1e-12, distance * 1e-12))
            result.Add(targetZ);
        else
            result[^1] = targetZ;
        return result;
    }

    private static NcPreparedRoute PrepareRoute(Toolpath path, ConversionConfig config, int depthCount)
    {
        // Validate raw coordinates against MaxAxisMagnitude before quantization.
        foreach (var rawPoint in path.Points)
        {
            ValidateAxis(rawPoint.X);
            ValidateAxis(rawPoint.Y);
        }
        // TryQuantizeClosedRoute already quantizes with AwayFromZero and validates
        // non-zero segments and NTS Polygon area/validity — no duplicate polygon check needed.
        if (!RouteGeometryHelper.TryQuantizeClosedRoute(path.Points, out var quantized))
            throw new ArgumentException($"刀路 {path.ContourId} 存在重复点、非有限坐标或按 0.001 mm 舍入后退化的线段，未生成部分 NC。");

        var points = quantized.Points;
        var lengths = quantized.SegmentLengths;
        var segmentCount = lengths.Length;
        var start = points[0];

        if (config.Machining.EntryMode == EntryMode.Vertical)
        {
            var verticalFinish = new Point2[segmentCount];
            for (var i = 0; i < segmentCount; i++)
                verticalFinish[i] = points[i + 1];
            return new(start, [], verticalFinish);
        }

        var perimeter = quantized.Perimeter;
        var target = config.Machining.RampLength;
        if (!RouteGeometryHelper.TryAdvanceAlongQuantizedRoute(quantized, 0, target,
                out var targetPosition, out var hasEffectiveMovement) || !hasEffectiveMovement)
            throw new ArgumentException($"刀路 {path.ContourId} 的斜坡长度无法可靠计算。");
        var minimumBlocks = (Math.Floor(target / perimeter) * segmentCount + segmentCount + 4) * depthCount;
        if (!double.IsFinite(minimumBlocks) || minimumBlocks > NcGenerator.MaxMotionBlocks)
            throw new ArgumentException($"刀路 {path.ContourId} 的多圈斜坡超过 {NcGenerator.MaxMotionBlocks} 个运动块，未生成部分 NC。");

        var ramp = new List<NcRampStep>();
        var travelled = 0d;
        var edge = 0;
        var end = start;
        while (travelled < target)
        {
            if ((ramp.Count + segmentCount + 5L) * depthCount > NcGenerator.MaxMotionBlocks)
                throw new ArgumentException($"刀路 {path.ContourId} 的斜坡超过 {NcGenerator.MaxMotionBlocks} 个运动块，未生成部分 NC。");
            var advance = Math.Min(lengths[edge], target - travelled);
            var fraction = advance / lengths[edge];
            var a = points[edge];
            var b = points[edge + 1];
            var nextTravelled = Math.Min(target, travelled + advance);
            if (nextTravelled <= travelled) throw new ArgumentException($"刀路 {path.ContourId} 的斜坡长度无法可靠计算。");
            var next = nextTravelled >= target
                ? targetPosition.Point
                : fraction >= 1 ? b : RouteGeometryHelper.Quantize(
                    new Point2(a.X + (b.X - a.X) * fraction, a.Y + (b.Y - a.Y) * fraction));
            travelled = nextTravelled;
            if (next != end) ramp.Add(new(next, travelled / target));
            else if (ramp.Count > 0) ramp[^1] = ramp[^1] with { Fraction = travelled / target };
            end = next;
            if (fraction >= 1 || end == b) edge = (edge + 1) % segmentCount;
        }
        if (ramp.Count == 0) throw new ArgumentException($"刀路 {path.ContourId} 的斜坡按 0.001 mm 舍入后没有有效 XY 移动。");
        ramp[^1] = ramp[^1] with { Fraction = 1 };

        // Finish one entire closed lap from the ramp endpoint, including the entrance portion.
        var finish = new List<Point2>(segmentCount + 1);
        var previous = end;
        for (var index = 0; index < segmentCount; index++)
        {
            var next = points[(edge + index + 1) % segmentCount];
            if (next != previous) { finish.Add(next); previous = next; }
        }
        if (previous != end) finish.Add(end);
        return new(start, ramp, finish);
    }

    public static void ValidateAxis(double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentException("NC 坐标必须是有限数值。");
        if (Math.Abs(value) > GeometryTolerances.MaxAxisMagnitude)
            throw new ArgumentException($"NC 坐标幅值不能超过 {GeometryTolerances.MaxAxisMagnitude:g} mm。");
    }

    /// <summary>
    /// Formats a coordinate to 0.001 mm using MidpointRounding.AwayFromZero,
    /// matching <see cref="RouteGeometryHelper.Quantize(double)"/> identically.
    /// </summary>
    public static string Axis(double value)
    {
        ValidateAxis(value);
        return GeometryMath.QuantizeAxis(value).ToString("F3", Invariant);
    }

    public static (string Text, double Value) Feed(double value)
    {
        if (!double.IsFinite(value) || value <= 0 || value > GeometryTolerances.MaxFeedRate)
            throw new ArgumentException($"NC 进给必须是大于零且不超过 {GeometryTolerances.MaxFeedRate:g} 的有限数值。");
        var formatted = value.ToString("F3", Invariant).TrimEnd('0').TrimEnd('.');
        var parsed = double.Parse(formatted, Invariant);
        if (parsed <= 0) throw new ArgumentException("NC 进给按 0.001 mm/min 舍入后为零。");
        return (formatted, parsed);
    }

    public static string SafeComment(string value)
    {
        // Normalize before escaping, so full-width parentheses cannot terminate a comment.
        var normalized = value.Normalize(NormalizationForm.FormKD);
        var ascii = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
            ascii.Append(character switch
            {
                '(' => '[', ')' => ']', '%' => ' ',
                < ' ' or '\u007f' => ' ',
                > '\u007f' => '?',
                _ => character,
            });
        var singleLine = string.Join(' ', ascii.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return singleLine.Length > 48 ? singleLine[..48] : singleLine;
    }
}
