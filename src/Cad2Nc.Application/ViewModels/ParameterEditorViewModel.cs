using System.Globalization;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Cad2Nc.Application.ViewModels;

/// <summary>One numeric draft store and commit path for both parameter panels.</summary>
public sealed partial class ParameterEditorViewModel : ObservableObject
{
    private readonly Dictionary<string, string> pendingDraftTexts = new(StringComparer.Ordinal);
    private readonly WorkbenchSession Session;
    private readonly UiInteractionGate Gate;
    [ObservableProperty] private bool followToolOffset;

    public ParameterEditorViewModel(WorkbenchSession session, UiInteractionGate gate)
    {
        Session = session;
        Gate = gate;
        followToolOffset = session.Config.Tool.ToolNumber == session.Config.Tool.LengthOffset;
    }

    public bool HasDrafts => pendingDraftTexts.Count > 0;
    public bool HasPendingDraft(string field) => pendingDraftTexts.ContainsKey(field);

    public void ClearPendingDrafts()
    {
        if (pendingDraftTexts.Count == 0) return;
        pendingDraftTexts.Clear();
    }

    public string? GetFieldError(string field) =>
        Session.ValidationErrors.TryGetValue(field, out var error) ? error : null;

    public string FormatParameterText(string field, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (pendingDraftTexts.TryGetValue(field, out var draft))
            return draft;

        culture ??= CultureInfo.InvariantCulture;
        if (Session.TryGetRejectedNumber(field, out var rejected))
            return double.IsFinite(rejected) ? rejected.ToString("G", culture) : "";

        var number = GetParameterNumber(field);
        return double.IsFinite(number) ? number.ToString(field == nameof(MachiningConfig.LeaveSkin) ? "0.0" : "G", culture) : "";
    }

    // Numeric parameter value projections (preserving rejected edits cleanly)
    public double GetParameterNumber(string field)
    {
        if (Session.TryGetRejectedNumber(field, out var rejected))
            return rejected;
        return field switch
        {
            nameof(ToolConfig.ToolNumber) => Session.Config.Tool.ToolNumber,
            nameof(ToolConfig.LengthOffset) => Session.Config.Tool.LengthOffset,
            nameof(ToolConfig.Diameter) => Session.Config.Tool.Diameter,
            nameof(MachiningConfig.SpindleSpeed) => Session.Config.Machining.SpindleSpeed,
            nameof(MachiningConfig.CuttingFeed) => Session.Config.Machining.CuttingFeed,
            nameof(MachiningConfig.PlungeFeed) => Session.Config.Machining.PlungeFeed,
            nameof(MachiningConfig.CuttingDepth) => Session.Config.Machining.CuttingDepth,
            nameof(MachiningConfig.SafeZ) => Session.Config.Machining.SafeZ,
            nameof(MachiningConfig.MaxStepDown) => Session.Config.Machining.MaxStepDown,
            nameof(MachiningConfig.LeaveSkin) => Session.Config.Machining.LeaveSkin,
            nameof(MachiningConfig.EdgeAllowance) => Session.Config.Machining.EdgeAllowance,
            nameof(MachiningConfig.BoardThickness) => Session.Config.Machining.BoardThickness,
            nameof(MachiningConfig.RampLength) => Session.Config.Machining.RampLength,
            nameof(MachiningConfig.RampFeed) => Session.Config.Machining.RampFeed,
            nameof(MachineConfig.ParkX) => Session.Config.Machine.ParkX,
            nameof(MachineConfig.ParkY) => Session.Config.Machine.ParkY,
            nameof(MachineConfig.ParkZ) => Session.Config.Machine.ParkZ,
            "ManualOriginX" => Session.Workpiece.ManualOrigin?.X ?? double.NaN,
            "ManualOriginY" => Session.Workpiece.ManualOrigin?.Y ?? double.NaN,
            _ => double.NaN
        };
    }

    /// <summary>
    /// Parses, normalizes, and commits a numeric parameter string using <see cref="NumberInputNormalizer"/>
    /// (preserving decimal-dot fallback under comma-decimal locales). Returns true if parsed cleanly.
    /// </summary>
    public bool TryCommitParameterText(string field, string? rawText, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Gate.IsConfigurationBlocked || Session.IsNcDocument) return false;

        var parsed = NumberInputNormalizer.ParseText(rawText, culture);
        if (!double.IsFinite(parsed))
        {
            pendingDraftTexts[field] = rawText ?? "";
            if (field is "ManualOriginX" or "ManualOriginY")
                Session.UpdateManualOriginCoordinate(field, double.NaN);
            else
                Session.SetInputError(field, "请核对小数点和分组，例如 17.5", double.NaN);
            return false;
        }

        return CommitParameterNumber(field, parsed);
    }

    public bool CommitParameterNumber(string field, double value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (Gate.IsConfigurationBlocked || Session.IsNcDocument) return false;

        var normalized = NumberInputNormalizer.Normalize(field, value);
        if (!double.IsFinite(normalized))
        {
            if (field is "ManualOriginX" or "ManualOriginY")
                Session.UpdateManualOriginCoordinate(field, double.NaN);
            else
                Session.SetInputError(field, "请输入有效数字", double.NaN);
            return false;
        }

        if (field is "ManualOriginX" or "ManualOriginY")
        {
            pendingDraftTexts.Remove(field);
            Session.UpdateManualOriginCoordinate(field, normalized);
            return true;
        }

        if (field == nameof(ToolConfig.LengthOffset))
            FollowToolOffset = false;

        if (field is nameof(ToolConfig.ToolNumber) or nameof(ToolConfig.LengthOffset) or nameof(MachiningConfig.SpindleSpeed))
        {
            if (Math.Truncate(normalized) != normalized || normalized < int.MinValue || normalized > int.MaxValue)
            {
                pendingDraftTexts[field] = normalized.ToString("G", CultureInfo.InvariantCulture);
                Session.SetInputError(field, "请输入整数", normalized);
                return false;
            }

            var intValue = (int)normalized;
            pendingDraftTexts.Remove(field);
            Session.SetInputError(field, null);
            var current = Session.Config;
            if (field == nameof(ToolConfig.ToolNumber))
            {
                if (FollowToolOffset)
                {
                    pendingDraftTexts.Remove(nameof(ToolConfig.LengthOffset));
                    Session.SetInputError(nameof(ToolConfig.LengthOffset), null);
                }
                Session.UpdateConfig(current with
                {
                    Tool = current.Tool with
                    {
                        ToolNumber = intValue,
                        LengthOffset = FollowToolOffset ? intValue : current.Tool.LengthOffset
                    }
                });
            }
            else if (field == nameof(ToolConfig.LengthOffset))
            {
                Session.UpdateConfig(current with { Tool = current.Tool with { LengthOffset = intValue } });
            }
            else
            {
                Session.UpdateConfig(current with { Machining = current.Machining with { SpindleSpeed = intValue } });
            }
            return true;
        }

        pendingDraftTexts.Remove(field);
        Session.SetInputError(field, null);
        var c = Session.Config;
        var updated = field switch
        {
            nameof(ToolConfig.Diameter) => c with { Tool = c.Tool with { Diameter = normalized } },
            nameof(MachiningConfig.CuttingFeed) => c with { Machining = c.Machining with { CuttingFeed = normalized } },
            nameof(MachiningConfig.PlungeFeed) => c with { Machining = c.Machining with { PlungeFeed = normalized } },
            nameof(MachiningConfig.CuttingDepth) => c with { Machining = c.Machining with { CuttingDepth = normalized } },
            nameof(MachiningConfig.SafeZ) => c with { Machining = c.Machining with { SafeZ = normalized } },
            nameof(MachiningConfig.MaxStepDown) => c with { Machining = c.Machining with { MaxStepDown = normalized } },
            nameof(MachiningConfig.LeaveSkin) => c with { Machining = c.Machining with { LeaveSkin = normalized } },
            nameof(MachiningConfig.EdgeAllowance) => c with { Machining = c.Machining with { EdgeAllowance = normalized } },
            nameof(MachiningConfig.BoardThickness) => c with { Machining = c.Machining with { BoardThickness = normalized } },
            nameof(MachiningConfig.RampLength) => c with { Machining = c.Machining with { RampLength = normalized } },
            nameof(MachiningConfig.RampFeed) => c with { Machining = c.Machining with { RampFeed = normalized } },
            nameof(MachineConfig.ParkX) => c with { Machine = c.Machine with { ParkX = normalized } },
            nameof(MachineConfig.ParkY) => c with { Machine = c.Machine with { ParkY = normalized } },
            nameof(MachineConfig.ParkZ) => c with { Machine = c.Machine with { ParkZ = normalized } },
            _ => throw new ArgumentException($"未知的数值参数字段：{field}", nameof(field))
        };
        Session.UpdateConfig(updated);
        return true;
    }

    partial void OnFollowToolOffsetChanged(bool value)
    {
        if (!value || Gate.IsConfigurationBlocked || Session.IsNcDocument) return;
        pendingDraftTexts.Remove(nameof(ToolConfig.LengthOffset));
        Session.SetInputError(nameof(ToolConfig.LengthOffset), null);
        if (Session.Config.Tool.LengthOffset != Session.Config.Tool.ToolNumber)
            Session.UpdateConfig(Session.Config with { Tool = Session.Config.Tool with { LengthOffset = Session.Config.Tool.ToolNumber } });
    }
}
