using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cad2Nc.Core;

public readonly record struct NcPosition(double X, double Y, double Z, bool IsZKnown = true)
{
    public static NcPosition Lerp(NcPosition start, NcPosition end, double progress) => progress <= 0 ? start : progress >= 1 ? end : new(
        start.X + (end.X - start.X) * progress, start.Y + (end.Y - start.Y) * progress,
        start.Z + (end.Z - start.Z) * progress, start.IsZKnown && end.IsZKnown);
}

public enum NcMotionKind { Rapid, Linear, ArcClockwise, ArcCounterclockwise }

/// <summary>Arc geometry in millimetres. Sweep is positive counterclockwise, negative clockwise.</summary>
public sealed record NcArcGeometry(double CenterX, double CenterY, double Radius, double StartAngle, double SweepAngle);

public sealed record NcMotion(NcPosition Start, NcPosition End, NcMotionKind Kind, double FeedRate,
    int LineIndex, int PathNumber, int PassNumber, int PassCount, string PathLabel,
    double StartSeconds, double DurationSeconds, NcArcGeometry? Arc = null)
{
    public int OperationNumber { get; internal init; }
    public int OperationCount { get; internal init; }
    public double EndSeconds => StartSeconds + DurationSeconds;
    public NcPosition Sample(double progress)
    {
        if (!double.IsFinite(progress)) throw new ArgumentOutOfRangeException(nameof(progress));
        if (progress <= 0) return Start;
        if (progress >= 1) return End;
        var linear = NcPosition.Lerp(Start, End, progress);
        if (Arc is not { } arc) return linear;
        var angle = arc.StartAngle + arc.SweepAngle * progress;
        return new(arc.CenterX + arc.Radius * Math.Cos(angle), arc.CenterY + arc.Radius * Math.Sin(angle), linear.Z, linear.IsZKnown);
    }

    /// <summary>Display approximation only; playback and timing use the original analytic arc.</summary>
    public int PreviewSegmentCount
    {
        get
        {
            if (Arc is not { } arc) return 1;
            var chordAngle = 2 * Math.Acos(Math.Clamp(1 - .02 / arc.Radius, -1, 1));
            var step = Math.Min(Math.PI / 36, chordAngle);
            return Math.Max(1, (int)Math.Ceiling(Math.Abs(arc.SweepAngle) / step));
        }
    }

    public IEnumerable<NcPosition> GetPreviewPoints()
    {
        var count = PreviewSegmentCount;
        yield return Start;
        for (var index = 1; index < count; index++) yield return Sample((double)index / count);
        yield return End;
    }
}

public sealed record NcPlaybackFrame(NcPosition Position, int MotionIndex, double MotionProgress, NcMotion Motion);

public sealed record NcBounds(double MinX, double MinY, double MaxX, double MaxY, double? MinZ, double? MaxZ)
{
    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
}

/// <summary>Programmed work coordinates; machine offsets and rapid times are not machine simulation.</summary>
public sealed class NcPlaybackProgram
{
    public ImmutableArray<NcMotion> Motions { get; }
    public NcPosition? InitialPosition { get; }
    public string WorkCoordinateSystem { get; }
    public NcBounds? Bounds { get; }
    public double DurationSeconds => Motions.IsEmpty ? 0 : Motions[^1].EndSeconds;

    internal NcPlaybackProgram(ImmutableArray<NcMotion> motions, NcPosition? initialPosition, string workCoordinateSystem = "G54")
    {
        Motions = motions; InitialPosition = initialPosition; WorkCoordinateSystem = workCoordinateSystem;
        var minX = double.PositiveInfinity; var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity; var maxY = double.NegativeInfinity;
        double? minZ = null, maxZ = null;
        void Include(NcPosition point)
        {
            minX = Math.Min(minX, point.X); minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X); maxY = Math.Max(maxY, point.Y);
            if (point.IsZKnown) { minZ = Math.Min(minZ ?? point.Z, point.Z); maxZ = Math.Max(maxZ ?? point.Z, point.Z); }
        }
        if (initialPosition is { } initial) Include(initial);
        foreach (var motion in motions)
        {
            Include(motion.Start); Include(motion.End);
            if (motion.Arc is not { } arc) continue;
            for (var quadrant = 0; quadrant < 4; quadrant++)
            {
                var angle = quadrant * Math.PI / 2;
                var delta = (arc.SweepAngle > 0 ? angle - arc.StartAngle : arc.StartAngle - angle) % Math.Tau;
                if (delta < 0) delta += Math.Tau;
                if (delta <= Math.Abs(arc.SweepAngle) + 1e-10)
                    Include(new(arc.CenterX + arc.Radius * Math.Cos(angle), arc.CenterY + arc.Radius * Math.Sin(angle), 0, false));
            }
        }
        if (double.IsFinite(minX)) Bounds = new(minX, minY, maxX, maxY, minZ, maxZ);
    }

    /// <summary>Return the first motion on or after the selected source row, or the end sentinel.</summary>
    public int FindMotionByLine(int lineIndex)
    {
        var low = 0;
        var high = Motions.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Motions[middle].LineIndex < lineIndex) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    public NcPlaybackFrame? Sample(double seconds)
    {
        if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (Motions.IsEmpty) return null;
        seconds = Math.Clamp(seconds, 0, DurationSeconds);
        var low = 0; var high = Motions.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Motions[middle].EndSeconds <= seconds) low = middle + 1;
            else high = middle;
        }
        var index = Math.Min(low, Motions.Length - 1);
        var motion = Motions[index];
        var progress = motion.DurationSeconds <= 0 || seconds >= motion.EndSeconds ? 1 : Math.Clamp((seconds - motion.StartSeconds) / motion.DurationSeconds, 0, 1);
        return new(motion.Sample(progress), index, progress, motion);
    }
}

/// <summary>Reads a bounded, explicit subset of metric/imperial G-code in programmed work coordinates.</summary>
public static partial class NcPlaybackParser
{
    public const double RapidFeedRate = NcPlaybackLimits.RapidFeedRate;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private const uint FeedDefaultGroupMask = (1u << 5) | (1u << 6);
    private const uint MotionDefaultGroupMask = (1u << 2) | (1u << 3) | (1u << 5) | (1u << 6) | (1u << 12);
    private const uint AxisLetterMask = (1u << ('X' - 'A')) | (1u << ('Y' - 'A')) | (1u << ('Z' - 'A'));

    [GeneratedRegex(@"^PATH\s+(\d+)\s+PASS\s+(\d+)/(\d+)(?:\s*:\s*(.*))?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PathCommentPattern();

    // Generated programs retain the stricter requirement to establish XYZ before cutting.
    public static NcPlaybackProgram Parse(string code) => ParseCore(code, false, CancellationToken.None, null);

    /// <summary>Strict generated-program parsing with only the configured terminal controller trailer enabled.</summary>
    public static NcPlaybackProgram ParseGenerated(string code, ConversionConfig config) =>
        ParseGenerated(code, config, CancellationToken.None);

    internal static NcPlaybackProgram ParseGenerated(string code, ConversionConfig config, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        return ParseCore(code, false, token, null, config.Machine.EmitM17);
    }

    internal static NcPlaybackProgram ParseExternal(string code, CancellationToken token, List<NcNotice> notices)
        => ParseCore(code, true, token, notices);

    private static NcPlaybackProgram ParseCore(string code, bool external, CancellationToken token, List<NcNotice>? notices,
        bool generatedM17 = false)
    {
        ArgumentNullException.ThrowIfNull(code);
        var motions = ImmutableArray.CreateBuilder<NcMotion>();
        double? x = null, y = null, z = null, feed = null;
        NcPosition? initial = null;
        NcMotionKind? mode = null;
        var unitScale = 1d; var absolute = true; var centerAbsolute = false;
        var workSystem = 54; var elapsed = 0d; var previewPoints = 0L;
        var pathNumber = 0; var passNumber = 0; var passCount = 0; var pathLabel = ""; var operationNumber = 0;
        var ended = false; var anchorNoted = false; var unknownZNoted = false;
        var hasLocated = false;
        int? pendingTrailerLine = null;
        uint specifiedMask = 0;
        uint defaultsUsedMask = 0;

        // Reused across every line to eliminate per-line Dictionary/HashSet/List/StringBuilder allocations.
        var words = new List<(char Letter, double Value)>(16);
        var letterValues = new double[26];
        var commentScratch = new StringBuilder(160);
        var maxLines = external ? NcPlaybackLimits.MaxLines : NcPlaybackLimits.MaxGeneratedLines;
        var maxMotions = external ? NcPlaybackLimits.MaxMotions : NcPlaybackLimits.MaxGeneratedMotions;

        using var reader = new StringReader(code);
        string? raw; var lineIndex = -1;
        while ((raw = reader.ReadLine()) is not null)
        {
            token.ThrowIfCancellationRequested();
            lineIndex++;
            if (lineIndex >= maxLines) throw GCodeLexer.Error(lineIndex, "程序超过播放行数上限。");

            var block = GCodeLexer.StripCommentsSpan(raw, lineIndex, commentScratch, ended ? null : comment =>
            {
                var match = PathCommentPattern().Match(comment);
                if (!match.Success) return;
                if (!int.TryParse(match.Groups[1].Value, Invariant, out pathNumber) || pathNumber < 1 ||
                    !int.TryParse(match.Groups[2].Value, Invariant, out passNumber) || passNumber < 1 ||
                    !int.TryParse(match.Groups[3].Value, Invariant, out passCount) || passCount < passNumber)
                    throw GCodeLexer.Error(lineIndex, "轮廓或分层编号无效。");
                pathLabel = match.Groups[4].Value;
                operationNumber++;
            });
            if (block.Length == 0 || (block.Length == 1 && block[0] == '%')) continue;
            if (ended) throw GCodeLexer.Error(lineIndex, "程序结束后仍有程序指令。");

            GCodeLexer.ReadWords(block, lineIndex, words);
            if (pendingTrailerLine is { } trailerLine)
            {
                if (!IsStandaloneMBlock(words, 30) && !(external && IsStandaloneMBlock(words, 2)))
                    throw GCodeLexer.Error(trailerLine, "仅支持程序末尾独立的 M17，之后必须直接以 M2/M30 结束；不能预览中途的控制器专用动作。");
                pendingTrailerLine = null;
            }

            uint presentLetters = 0;
            uint groupMask = 0;
            var hasEnd = false;
            var hasArcWord = false;
            var hasReferenceReturn = false;
            var hasTrailer = false;
            var hasCancelCycle = false;

            // Modal changes apply to the entire block, regardless of word order.
            for (var wordIndex = 0; wordIndex < words.Count; wordIndex++)
            {
                var (letter, value) = words[wordIndex];
                if (letter == 'G')
                {
                    var group = external && value == 28 ? 9 : GCodeLexer.GGroup(value);
                    if (group == 0) throw GCodeLexer.Error(lineIndex, $"不支持 G{GCodeLexer.Number(value)}，不能可靠预览此程序。");
                    var groupBit = 1u << group;
                    if ((groupMask & groupBit) != 0) throw GCodeLexer.Error(lineIndex, "同一行包含同组的多个 G 指令。");
                    groupMask |= groupBit;
                    specifiedMask |= groupBit;
                    switch (value)
                    {
                        case 0: mode = NcMotionKind.Rapid; break;
                        case 1: mode = NcMotionKind.Linear; break;
                        case 2: mode = NcMotionKind.ArcClockwise; break;
                        case 3: mode = NcMotionKind.ArcCounterclockwise; break;
                        case 80: hasCancelCycle = true; break;
                        case 20: unitScale = 25.4; break;
                        case 21: unitScale = 1; break;
                        case 28: hasReferenceReturn = true; break;
                        case 90: absolute = true; break;
                        case 91: absolute = false; break;
                        case 90.1: centerAbsolute = true; break;
                        case 91.1: centerAbsolute = false; break;
                        case >= 54 and <= 59:
                            if (workSystem != (int)value && hasLocated)
                                throw GCodeLexer.Error(lineIndex, "程序定位后切换工件坐标系需要机床偏置数据，暂不支持预览。");
                            workSystem = (int)value;
                            break;
                    }
                }
                else if (letter == 'M')
                {
                    if (value == 17 && (external || generatedM17)) hasTrailer = true;
                    else if (value is not (0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 30))
                        throw GCodeLexer.Error(lineIndex, $"不支持 M{GCodeLexer.Number(value)}，不能可靠预览此程序。");
                    hasEnd |= value is 2 or 30;
                }
                else
                {
                    var idx = letter - 'A';
                    var bit = 1u << idx;
                    if ((presentLetters & bit) != 0) throw GCodeLexer.Error(lineIndex, $"同一行重复设置 {letter}。");
                    presentLetters |= bit;
                    letterValues[idx] = value;
                    switch (letter)
                    {
                        case 'X': case 'Y': case 'Z': case 'F': break;
                        case 'I': case 'J': case 'R': hasArcWord = true; break;
                        case 'N': case 'O': case 'T': case 'H':
                            if (value < 0 || value > int.MaxValue || value != Math.Truncate(value))
                                throw GCodeLexer.Error(lineIndex, $"{letter} 编号无效。");
                            break;
                        case 'S':
                            if (value < 0) throw GCodeLexer.Error(lineIndex, "主轴转速无效。");
                            break;
                        default:
                            throw GCodeLexer.Error(lineIndex, $"不支持的 NC 字段 {letter}。");
                    }
                }
            }

            if (hasCancelCycle && (groupMask & (1u << 1)) == 0) mode = null;
            if (hasTrailer)
            {
                if (!IsStandaloneMBlock(words, 17))
                    throw GCodeLexer.Error(lineIndex, "M17 仅可作为程序末尾的独立指令，不能与运动或其它指令混用。");
                pendingTrailerLine = lineIndex;
                notices?.Add(new("末尾 M17 的功能由控制器定义，仅保留原文，不模拟其动作；预览仅包含此前显式编程轨迹，该指令的动作和时间未计入。", lineIndex));
                continue;
            }
            ended = hasEnd;
            if (HasLetter(presentLetters, 'F'))
            {
                defaultsUsedMask |= FeedDefaultGroupMask & ~specifiedMask;
                var converted = letterValues['F' - 'A'] * unitScale;
                if (!double.IsFinite(converted) || converted <= 0 || converted > GeometryTolerances.MaxFeedRate)
                    throw GCodeLexer.Error(lineIndex, "进给必须是大于零且不超过 1000000 mm/min 的有限数值。");
                feed = converted;
            }
            var hasAxis = (presentLetters & AxisLetterMask) != 0;
            if (hasReferenceReturn)
            {
                var nonZeroAxis =
                    (HasLetter(presentLetters, 'X') && letterValues['X' - 'A'] != 0) ||
                    (HasLetter(presentLetters, 'Y') && letterValues['Y' - 'A'] != 0) ||
                    (HasLetter(presentLetters, 'Z') && letterValues['Z' - 'A'] != 0);
                if (absolute || !hasAxis || hasArcWord || (groupMask & (1u << 1)) != 0 || hasCancelCycle || nonZeroAxis)
                    throw GCodeLexer.Error(lineIndex, "G28 仅支持 G91 模式下显式指定回零轴且位移全为 0 的形式（如 G91 G28 Z0），不能与其它运动混用。");
                var axes = new List<string>(3);
                if (HasLetter(presentLetters, 'X')) { x = null; axes.Add("X"); }
                if (HasLetter(presentLetters, 'Y')) { y = null; axes.Add("Y"); }
                if (HasLetter(presentLetters, 'Z')) { z = null; axes.Add("Z"); }
                notices!.Add(new($"G28 机床回参考点的运动未绘制、时间未计入；回零轴 {string.Join("/", axes)} 的工件坐标未知，需后续绝对坐标重新定位，未知起点的移动不绘制。", lineIndex));
                continue;
            }
            if (!hasAxis && !hasArcWord) continue;
            if (mode is null) throw GCodeLexer.Error(lineIndex, "坐标未指定 G00、G01、G02 或 G03 运动方式。");
            defaultsUsedMask |= MotionDefaultGroupMask & ~specifiedMask;
            var isArc = mode is NcMotionKind.ArcClockwise or NcMotionKind.ArcCounterclockwise;
            if (isArc && (specifiedMask & (1u << 4)) == 0) defaultsUsedMask |= 1u << 4;
            if (!isArc && hasArcWord) throw GCodeLexer.Error(lineIndex, "I、J、R 只能用于 G17 平面的圆弧运动。");
            var start = Position(x, y, z, external);
            if (mode != NcMotionKind.Rapid && feed is null) throw GCodeLexer.Error(lineIndex, "切削运动前必须设置有效进给 F。");
            if ((isArc || (!external && mode != NcMotionKind.Rapid)) && start is null)
                throw GCodeLexer.Error(lineIndex, "切削运动前必须建立完整起始位置和有效进给。");
            var nextX = ResolveAxis('X', x, presentLetters, letterValues, unitScale, absolute, lineIndex);
            var nextY = ResolveAxis('Y', y, presentLetters, letterValues, unitScale, absolute, lineIndex);
            var nextZ = ResolveAxis('Z', z, presentLetters, letterValues, unitScale, absolute, lineIndex);
            x = nextX; y = nextY; z = nextZ;
            hasLocated |= x is not null || y is not null || z is not null;
            var end = Position(x, y, z, external);
            if (end is null) continue;
            if (start is null)
            {
                initial ??= end;
                if (external && !anchorNoted)
                {
                    notices!.Add(new("起始位置未知：以首个完整的绝对 XY 位置作为预览起点，之前的移动不绘制。", lineIndex));
                    anchorNoted = true;
                }
                continue;
            }
            if (external && (!start.Value.IsZKnown || !end.Value.IsZKnown) && !unknownZNoted)
            {
                notices!.Add(new("部分区段未给出 Z：显示已知的 XY 路线，区段时间只计算已知轴的运动。", lineIndex));
                unknownZNoted = true;
            }
            if (motions.Count >= maxMotions) throw GCodeLexer.Error(lineIndex, "程序超过播放运动数量上限。");
            var arc = isArc ? MakeArc(start.Value, end.Value, presentLetters, letterValues, unitScale, centerAbsolute, mode == NcMotionKind.ArcClockwise, lineIndex) : null;
            var xyDistance = arc is null ? double.Hypot(end.Value.X - start.Value.X, end.Value.Y - start.Value.Y) : arc.Radius * Math.Abs(arc.SweepAngle);
            var zDistance = start.Value.IsZKnown && end.Value.IsZKnown ? end.Value.Z - start.Value.Z : 0;
            var distance = double.Hypot(xyDistance, zDistance);
            var effectiveFeed = mode == NcMotionKind.Rapid ? RapidFeedRate : feed!.Value;
            var duration = distance / effectiveFeed * 60;
            if (!double.IsFinite(duration) || !double.IsFinite(elapsed + duration))
                throw GCodeLexer.Error(lineIndex, "运动时间超过可表示范围。");
            var motion = new NcMotion(start.Value, end.Value, mode.Value, effectiveFeed, lineIndex, pathNumber, passNumber, passCount, pathLabel, elapsed, duration, arc)
            {
                OperationNumber = operationNumber,
            };
            previewPoints += motion.PreviewSegmentCount + 1L;
            if (external && previewPoints > NcPlaybackLimits.MaxPreviewPoints)
                throw GCodeLexer.Error(lineIndex, "轨迹超过 200 万显示点，保留源码与参数查看。");
            motions.Add(motion);
            elapsed += duration;
        }

        if (pendingTrailerLine is { } unfinishedTrailer)
            throw GCodeLexer.Error(unfinishedTrailer, "末尾 M17 后缺少独立的 M2/M30 程序结束指令。");
        if (operationNumber > 0)
            for (var index = 0; index < motions.Count; index++)
                if (motions[index].OperationNumber > 0)
                    motions[index] = motions[index] with { OperationCount = operationNumber };
        if (external && defaultsUsedMask != 0)
        {
            var defaults = new List<string>(6);
            if ((defaultsUsedMask & (1u << 2)) != 0) defaults.Add("G17 XY 平面");
            if ((defaultsUsedMask & (1u << 3)) != 0) defaults.Add("G90 绝对终点");
            if ((defaultsUsedMask & (1u << 4)) != 0) defaults.Add("G91.1 增量圆心");
            if ((defaultsUsedMask & (1u << 5)) != 0) defaults.Add("G94 每分钟进给");
            if ((defaultsUsedMask & (1u << 6)) != 0) defaults.Add("G21 毫米");
            if ((defaultsUsedMask & (1u << 12)) != 0) defaults.Add("G54 工件坐标系");
            notices!.Insert(0, new("未显式指定的初始模式按以下默认值预览：" + string.Join("、", defaults) + "。"));
        }
        return new(motions.ToImmutable(), initial, "G" + workSystem);
    }

    private static bool HasLetter(uint mask, char letter) => (mask & (1u << (letter - 'A'))) != 0;

    private static bool IsStandaloneMBlock(List<(char Letter, double Value)> words, double code)
    {
        var matches = 0;
        for (var i = 0; i < words.Count; i++)
        {
            var (letter, value) = words[i];
            if (letter == 'M' && value == code) matches++;
            else if (letter != 'N') return false;
        }
        return matches == 1;
    }

    private static NcPosition? Position(double? x, double? y, double? z, bool allowUnknownZ)
        => x is { } px && y is { } py && (z is not null || allowUnknownZ) ? new NcPosition(px, py, z ?? 0, z is not null) : null;

    private static double? ResolveAxis(char axis, double? current, uint presentLetters, double[] values, double scale, bool absolute, int line)
    {
        if (!HasLetter(presentLetters, axis)) return current;
        if (!absolute && current is null) throw GCodeLexer.Error(line, $"{axis} 起始位置未知，不能解释相对坐标。");
        return Axis(values[axis - 'A'] * scale + (absolute ? 0 : current!.Value), line);
    }

    private static NcArcGeometry MakeArc(NcPosition start, NcPosition end, uint presentLetters, double[] values, double scale, bool absoluteCenter, bool clockwise, int line)
    {
        var hasI = HasLetter(presentLetters, 'I');
        var hasJ = HasLetter(presentLetters, 'J');
        var hasR = HasLetter(presentLetters, 'R');
        var i = hasI ? values['I' - 'A'] : 0;
        var j = hasJ ? values['J' - 'A'] : 0;
        var r = hasR ? values['R' - 'A'] : 0;
        if (hasR && (hasI || hasJ)) throw GCodeLexer.Error(line, "圆弧不能同时使用 R 与 I/J。");
        double cx, cy, radius, sweep;
        if (hasR)
        {
            r *= scale; radius = Math.Abs(r);
            var dx = end.X - start.X; var dy = end.Y - start.Y; var chord = double.Hypot(dx, dy);
            if (radius <= 0 || chord <= 1e-10) throw GCodeLexer.Error(line, "R 圆弧需要非零半径和不同的起终点；整圆请使用 I/J。");
            if (chord > 2 * radius + 1e-8) throw GCodeLexer.Error(line, "R 圆弧半径小于起终点距离的一半。");
            var height = Math.Sqrt(Math.Max(0, radius * radius - chord * chord / 4));
            cx = (start.X + end.X) / 2 - dy / chord * height;
            cy = (start.Y + end.Y) / 2 + dx / chord * height;
            sweep = Sweep(start, end, cx, cy, clockwise, false);
            if ((r > 0 && Math.Abs(sweep) > Math.PI + 1e-10) || (r < 0 && Math.Abs(sweep) < Math.PI - 1e-10))
            {
                cx = (start.X + end.X) / 2 + dy / chord * height;
                cy = (start.Y + end.Y) / 2 - dx / chord * height;
                sweep = Sweep(start, end, cx, cy, clockwise, false);
            }
        }
        else
        {
            if (!hasI && !hasJ) throw GCodeLexer.Error(line, "圆弧必须给出 I/J 或 R。");
            if (absoluteCenter && (!hasI || !hasJ)) throw GCodeLexer.Error(line, "G90.1 绝对圆心必须同时指定 I 和 J。");
            cx = absoluteCenter ? i * scale : start.X + i * scale;
            cy = absoluteCenter ? j * scale : start.Y + j * scale;
            radius = double.Hypot(start.X - cx, start.Y - cy);
            var endRadius = double.Hypot(end.X - cx, end.Y - cy);
            if (radius <= 1e-10 || Math.Abs(radius - endRadius) > Math.Max(.01, radius * 1e-6))
                throw GCodeLexer.Error(line, "I/J 圆弧起终点半径不一致或半径为零。");
            var fullCircle = double.Hypot(end.X - start.X, end.Y - start.Y) <= Math.Max(1e-9, radius * 1e-11);
            sweep = Sweep(start, end, cx, cy, clockwise, fullCircle);
        }
        Axis(cx, line); Axis(cy, line);
        if (!double.IsFinite(radius) || radius > GeometryTolerances.MaxAxisMagnitude)
            throw GCodeLexer.Error(line, "圆弧半径超过预览范围。");
        return new(cx, cy, radius, Math.Atan2(start.Y - cy, start.X - cx), sweep);
    }

    private static double Sweep(NcPosition start, NcPosition end, double cx, double cy, bool clockwise, bool fullCircle)
    {
        if (fullCircle) return clockwise ? -Math.Tau : Math.Tau;
        var sweep = Math.Atan2(end.Y - cy, end.X - cx) - Math.Atan2(start.Y - cy, start.X - cx);
        if (clockwise) { while (sweep >= 0) sweep -= Math.Tau; }
        else { while (sweep <= 0) sweep += Math.Tau; }
        return sweep;
    }

    private static double Axis(double value, int lineIndex) =>
        double.IsFinite(value) && Math.Abs(value) <= GeometryTolerances.MaxAxisMagnitude
            ? value
            : throw GCodeLexer.Error(lineIndex, "坐标幅值超过 1000000 mm。");
}
