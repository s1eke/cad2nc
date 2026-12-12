using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cad2Nc.Application.ViewModels;

public sealed partial class WorkbenchViewModel
{
    // Simple Mode Alert Recovery routing
    public SimpleAlertRecoveryTarget? ResolveSimpleAlertRecoveryTarget()
    {
        foreach (var field in Session.ValidationErrors.Keys)
        {
            if (ParameterCatalog.RequiresAdvancedRecoveryField(field))
                return new(field, field is "Contours" or "CutSide", []);
        }

        foreach (var diagnostic in Session.Diagnostics
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .OrderByDescending(d => d.Severity == DiagnosticSeverity.Error ? 2 : d.RequiresConfirmation ? 1 : 0))
        {
            var isBatchIssue = diagnostic.Code.StartsWith("batch.", StringComparison.Ordinal);
            if (isBatchIssue || (IsMultiBoard && diagnostic.RelatedField == nameof(WorkpieceSetup.SheetContourId)))
            {
                var ids = diagnostic.ContourIds;
                var openContours = !ids.IsDefaultOrEmpty || diagnostic.RelatedField == "Contours";
                return new(diagnostic.RelatedField ?? nameof(WorkpieceSetup.SheetContourId), openContours, ids.IsDefault ? [] : ids);
            }
            if (ParameterCatalog.RequiresAdvancedRecoveryField(diagnostic.RelatedField))
            {
                var ids = diagnostic.ContourIds;
                var openContours = diagnostic.RelatedField is "CutSide" or "Contours";
                return new(diagnostic.RelatedField, openContours, ids.IsDefault ? [] : ids);
            }
        }

        if (IsMultiBoard && Session.GenerationOutcome == GenerationOutcome.Failed)
            return new(nameof(WorkpieceSetup.SheetContourId), false, []);

        return null;
    }

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void RecoverSimpleAlertToAdvanced()
    {
        var target = ResolveSimpleAlertRecoveryTarget();
        SetAdvancedMode(true);
        ActivePage = AppPage.Workbench;
        if (target is null) return;

        if (target.OpenContoursPanel)
        {
            Session.CurrentView = Session.CurrentView with
            {
                ActiveInspector = "Contours",
                LeftPanelOpen = true
            };
            if (!target.ContourIds.IsDefaultOrEmpty)
            {
                ContourSearchText = "";
                SelectedLayerFilter = AllLayersLabel;
                ApplyContourFilter();
                SetSelectedContours(target.ContourIds);
            }
            FocusRequestedField = target.Field;
        }
        else
        {
            Session.CurrentView = Session.CurrentView with
            {
                ActiveInspector = "Parameters",
                RightPanelOpen = true
            };
            FocusRequestedField = target.Field;
        }

        RecoveryNavigationRequested?.Invoke(this, new RecoveryNavigationEventArgs(target));
    }

    /// <summary>Executes Simple Mode primary alert action: focuses core parameter, opens diagnostics, or routes to Advanced Mode.</summary>
    [RelayCommand]
    private void HandleSimpleAlertPrimaryAction()
    {
        var errors = Session.ValidationErrors;
        if (errors.Count > 0)
        {
            var firstField = errors.Keys.First();
            if (ParameterCatalog.IsSimpleCoreField(firstField))
            {
                FocusRequestedField = firstField;
                RecoveryNavigationRequested?.Invoke(this, new RecoveryNavigationEventArgs(
                    new SimpleAlertRecoveryTarget(firstField, false, [])));
                return;
            }
            if (DiagnosticGroups.Count > 0)
            {
                OpenResultsRoute(WorkbenchResultRoute.Diagnostics);
                return;
            }
            if (CanToggleMode())
                RecoverSimpleAlertToAdvanced();
            return;
        }
        OpenResultsRoute(WorkbenchResultRoute.Diagnostics);
    }

    private void RebuildDiagnosticGroups()
    {
        if (diagnosticVersion == Session.DiagnosticVersion && ReferenceEquals(diagnosticDocument, Session.NcDocument)) return;
        diagnosticVersion = Session.DiagnosticVersion;
        diagnosticDocument = Session.NcDocument;
        DiagnosticGroups.Clear();
        if (Session.IsNcDocument && Session.NcDocument is { } ncDoc)
        {
            foreach (var group in ncDoc.Notices.GroupBy(notice => notice.Message))
            {
                var count = group.Count();
                var lines = group.Where(notice => notice.LineIndex is not null)
                    .Select(notice => notice.LineIndex!.Value + 1)
                    .Distinct().Order().ToArray();
                var first = group.First();
                var summary = count == 1 && first.LineIndex is { } line
                    ? $"第 {line + 1} 行：{first.Message}"
                    : count > 1 ? $"{first.Message}（共 {count} 项）" : first.Message;
                var location = lines.Length == 0 ? "" : $"\n\n出现行：{string.Join("、", lines)}";
                var details = count > 1 ? $"原始出现 {count} 次{location}\n\n{first.Message}" : first.Message;
                DiagnosticGroups.Add(new DiagnosticGroupItem(
                    "nc.notice", "NC 解析提示", summary, details,
                    DiagnosticSeverity.Information, count, null, [], "",
                    lines.Select(line => line - 1).ToImmutableArray()));
            }
            if (ncDoc.PlaybackError is { } error)
            {
                DiagnosticGroups.Add(new DiagnosticGroupItem(
                    "nc.playback_error", "轨迹无法预览", "轨迹无法预览", error,
                    DiagnosticSeverity.Warning, 1, null, [], ""));
            }
            return;
        }

        foreach (var grouped in InspectionService.GroupDiagnostics(Session.Diagnostics))
        {
            var (title, guidance) = InspectionService.DiagnosticGuidance(grouped);
            var summary = grouped.Code switch
            {
                "reader.unsupported" => $"CAD 兼容性诊断 │ {grouped.Count} 项，请核对图纸完整性",
                "reader.notice" => $"CAD 读取提示 │ {grouped.Count} 项",
                "reader.reference" => $"CAD 非图形对象与引用提示 │ {grouped.Count} 项",
                _ => grouped.Count > 1
                    ? $"{grouped.Message.Replace("open or invalid linework", "未闭合或无效边线", StringComparison.Ordinal)}（共 {grouped.Count} 项）"
                    : grouped.Message.Replace("open or invalid linework", "未闭合或无效边线", StringComparison.Ordinal)
            };
            var details = grouped.Remedy ?? guidance;
            DiagnosticGroups.Add(new DiagnosticGroupItem(
                grouped.Code, title, summary, details,
                grouped.Severity, grouped.Count, grouped.RelatedField,
                grouped.ContourIds,
                InspectionService.ActionFor(grouped.RelatedField, grouped.ContourIds)));
        }
    }

    private SimpleAlertState BuildSimpleAlertState()
    {
        if (Session.IsNcDocument || Session.Document is null)
            return SimpleAlertState.Hidden;

        var recoveryTarget = ResolveSimpleAlertRecoveryTarget();
        var errors = Session.ValidationErrors;
        if (errors.Count > 0)
        {
            var first = errors.First();
            var label = ParameterCatalog.GetLabel(first.Key);
            var isCore = ParameterCatalog.IsSimpleCoreField(first.Key);
            return new SimpleAlertState(
                IsVisible: true,
                Severity: NoticeSeverity.Error,
                Headline: $"{label}需要修正：{first.Value}",
                Detail: isCore
                    ? "请直接在当前面板修正该参数后再生成刀路。"
                    : "该参数位于高级模式面板，可一键切换并定位修改。",
                PrimaryActionLabel: isCore ? "定位参数" : "查看详情",
                ShowAdvancedAction: recoveryTarget is not null,
                RecoveryTarget: recoveryTarget);
        }

        var primaryDiagnostic = Session.Diagnostics
            .OrderByDescending(d => d.Severity == DiagnosticSeverity.Error ? 3
                : d.Severity == DiagnosticSeverity.Warning && d.RequiresConfirmation ? 2
                : d.Severity == DiagnosticSeverity.Warning ? 1
                : 0)
            .FirstOrDefault();

        if (primaryDiagnostic is null || primaryDiagnostic.Severity == DiagnosticSeverity.Information)
            return SimpleAlertState.Hidden;

        var (_, guidance) = InspectionService.DiagnosticGuidance(primaryDiagnostic);
        var headline = FormatSimpleAlertHeadline(primaryDiagnostic);
        var detail = !string.IsNullOrWhiteSpace(primaryDiagnostic.Remedy)
            ? primaryDiagnostic.Remedy.Trim()
            : guidance;

        return new SimpleAlertState(
            IsVisible: true,
            Severity: primaryDiagnostic.Severity == DiagnosticSeverity.Error ? NoticeSeverity.Error : NoticeSeverity.Warning,
            Headline: headline,
            Detail: detail,
            PrimaryActionLabel: "查看详情",
            ShowAdvancedAction: recoveryTarget is not null,
            RecoveryTarget: recoveryTarget);
    }

    private static string FormatSimpleAlertHeadline(Diagnostic diagnostic)
    {
        var raw = diagnostic.Code switch
        {
            "reader.unsupported" => "CAD 兼容性提示：部分实体未完全识别，请对照原图核对",
            "reader.reference" => "CAD 非图形对象与引用提示",
            _ => diagnostic.Message.Replace("open or invalid linework", "未闭合或无效边线", StringComparison.Ordinal)
        };
        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var first = lines.Length > 0 ? lines[0] : raw.Trim();
        if (first.Length > 120) return first[..119].TrimEnd() + "…";
        return lines.Length > 1 ? first + "…" : first;
    }
}
