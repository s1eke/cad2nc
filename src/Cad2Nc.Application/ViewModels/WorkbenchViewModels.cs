using System.Collections.Immutable;
using Cad2Nc.Core;

namespace Cad2Nc.Application.ViewModels;

public enum AppPage { Workbench, Guide, Settings }

public enum NoticeSeverity { Info, Success, Warning, Error }

/// <summary>Structured transient notice replacing Chinese prefix matching on status strings.</summary>
public sealed record TransientNotice(
    string Title,
    string Message,
    NoticeSeverity Severity,
    string? ActionLabel = null,
    string? ActionTarget = null,
    string? ToolTip = null,
    long Id = 0);

/// <summary>Grouped diagnostic entry displayed in the diagnostics drawer and inspection summary.</summary>
public sealed record DiagnosticGroupItem(
    string Code,
    string Title,
    string Summary,
    string Details,
    DiagnosticSeverity Severity,
    int OccurrenceCount,
    string? RelatedField,
    ImmutableArray<string> ContourIds,
    string ActionLabel,
    ImmutableArray<int> SourceLineIndices = default)
{
    public string SeverityLabel => Severity switch
    {
        DiagnosticSeverity.Error => "错误",
        DiagnosticSeverity.Warning => "注意",
        _ => "提示"
    };

    public bool HasContours => !ContourIds.IsDefaultOrEmpty;
    public bool HasSourceLines => !SourceLineIndices.IsDefaultOrEmpty;
}

/// <summary>External read-only NC parameter row.</summary>
public sealed record NcParameterDisplayItem(string Name, string DisplayValue);

/// <summary>Selectable motherboard candidate entry for the workpiece sheet selector.</summary>
public sealed record SheetChoiceItem(string? Id, string Label);

/// <summary>Target describing how Simple Mode routes an operator to Advanced Mode recovery.</summary>
public sealed record SimpleAlertRecoveryTarget(
    string? Field,
    bool OpenContoursPanel,
    ImmutableArray<string> ContourIds);

/// <summary>Complete presentation model for the Simple Mode alert banner.</summary>
public sealed record SimpleAlertState(
    bool IsVisible,
    NoticeSeverity Severity,
    string Headline,
    string Detail,
    string PrimaryActionLabel,
    bool ShowAdvancedAction,
    SimpleAlertRecoveryTarget? RecoveryTarget)
{
    public static SimpleAlertState Hidden { get; } = new(false, NoticeSeverity.Info, "", "", "", false, null);
}

/// <summary>Operator reference card shown on the Guide page.</summary>
public sealed record GuideCardItem(
    int Index,
    string Eyebrow,
    string Title,
    string Details,
    string? CurrentValue,
    string? RelatedField,
    bool HasDocument = false,
    bool IsActionEnabled = true)
{
    public string IndexText => $"{Index:D2}";
    public string EyebrowDisplay => "// " + Eyebrow;
    public bool HasCurrentValue => CurrentValue is not null;
    public string CurrentValueDisplay => CurrentValue is null ? "" : "当前任务 │ " + CurrentValue;
    public string ActionLabel => RelatedField == "Contours" ? "查看加工轮廓" : "查看相关参数";
    public bool HasAction => (HasDocument || CurrentValue is not null) && RelatedField is not null;
}

/// <summary>Immutable playback telemetry snapshot derived from <see cref="NcPlaybackController"/>.</summary>
public sealed record PlaybackViewState(
    bool CanPlay,
    bool IsPlaying,
    double PositionSeconds,
    double DurationSeconds,
    double Progress,
    double Speed,
    string PositionText,
    string DurationText,
    int? CurrentLineIndex)
{
    internal static PlaybackViewState Capture(WorkbenchSession session)
    {
        var playback = session.Playback;
        var duration = playback.Program?.DurationSeconds ?? 0;
        return new(
            CanPlay: session.CanPlay,
            IsPlaying: playback.IsPlaying,
            PositionSeconds: playback.PositionSeconds,
            DurationSeconds: duration,
            Progress: playback.Progress,
            Speed: playback.Speed,
            PositionText: FormatClock(playback.PositionSeconds),
            DurationText: FormatClock(duration),
            CurrentLineIndex: playback.Frame?.Motion.LineIndex);
    }

    private static string FormatClock(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return "00:00";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    public static PlaybackViewState Empty { get; } = new(false, false, 0, 0, 0, 10, "00:00", "00:00", null);
}

/// <summary>Event payload emitted when the ViewModel requests the View to focus a control or contour set.</summary>
public sealed class RecoveryNavigationEventArgs(SimpleAlertRecoveryTarget target) : EventArgs
{
    public SimpleAlertRecoveryTarget Target { get; } = target;
}
