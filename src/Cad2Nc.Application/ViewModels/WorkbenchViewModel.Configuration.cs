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
    // Configuration & workpiece projections
    public ConversionConfig Config => Session.Config;
    public WorkpieceSetup Workpiece => Session.Workpiece;
    public IReadOnlyDictionary<string, string> ValidationErrors => Session.ValidationErrors;
    public IReadOnlyList<InspectionItem> InspectionItems => Session.InspectionItems;
    public int SheetCandidateCount => Session.SheetCandidates.Count;
    public bool IsMultiBoard => SheetCandidateCount > 1;
    public bool IsConfigurationCustomized => Session.Config != configurationBaseline;
    public string MachineConfigurationSummary => IsConfigurationCustomized
        ? "当前任务已自定义 · 切换机床会应用该机床内置参数"
        : ConfigurationName;
    public bool HasReusableConfigurationErrors =>
        InputValidationTracker.HasReusableConfigurationErrors(Session.Config, Session.ValidationErrors);
    public bool AreParametersEnabled => !Gate.IsConfigurationBlocked && !Session.IsNcDocument;
    public bool CanEditOriginMode => !IsMultiBoard && AreParametersEnabled;
    public bool CanSelectSheetContour => !IsMultiBoard && Session.Document is not null && AreParametersEnabled;
    public bool CanOpenResults => Session.ImportSummary is not null || Session.IsNcDocument || Session.Plan is not null || Session.IsBatchMode || DiagnosticGroups.Count > 0;
    public bool CanBatchExport => !Gate.IsConfigurationBlocked && Session.CanGenerate && IsMultiBoard;
    public bool CanSaveTask => Session.CanSaveTask && !Gate.IsConfigurationBlocked;
    public bool CanExport => Session.CanExport && !Gate.IsConfigurationBlocked;
    public bool CanCopyNc => Session.CanCopy && !Gate.IsConfigurationBlocked;

    // Typed parameter properties for direct two-way or command binding
    public MachineProfile MachineProfile => Session.Config.Machine.Profile;
    public ZReference ZReference
    {
        get => Session.Config.Machining.ZReference;
        set => UpdateConfigGuarded(c => c with { Machining = c.Machining with { ZReference = value } });
    }
    public OriginMode OriginMode
    {
        get => Session.Config.OriginMode;
        set => UpdateConfigGuarded(c => c with { OriginMode = value });
    }
    public EntryMode EntryMode
    {
        get => Session.Config.Machining.EntryMode;
        set => UpdateConfigGuarded(c => c with { Machining = c.Machining with { EntryMode = value } });
    }
    public ToolChangeMode ToolChangeMode
    {
        get => Session.Config.Machine.ToolChange;
        set => UpdateConfigGuarded(c => c with { Machine = c.Machine with { ToolChange = value } });
    }
    public SpindleDirection SpindleDirection
    {
        get => Session.Config.Tool.SpindleDirection;
        set => UpdateConfigGuarded(c => c with { Tool = c.Tool with { SpindleDirection = value } });
    }
    public CutDirection CutDirection
    {
        get => Session.Config.Machining.CutDirection;
        set => UpdateConfigGuarded(c => c with { Machining = c.Machining with { CutDirection = value } });
    }
    public bool UseProgramEnvelope
    {
        get => Session.Config.Machine.UseProgramEnvelope;
        set => UpdateConfigGuarded(c => c with { Machine = c.Machine with { UseProgramEnvelope = value } });
    }
    public bool ParkAtEnd
    {
        get => Session.Config.Machine.ParkAtEnd;
        set => UpdateConfigGuarded(c => c with { Machine = c.Machine with { ParkAtEnd = value } });
    }
    public bool EmitM17
    {
        get => Session.Config.Machine.EmitM17;
        set => UpdateConfigGuarded(c => c with { Machine = c.Machine with { EmitM17 = value } });
    }
    public bool LayeredCutting
    {
        get => Session.Config.Machining.LayeredCutting;
        set => UpdateConfigGuarded(c => c with { Machining = c.Machining with { LayeredCutting = value } });
    }
    public bool PrioritizePartStability
    {
        get => Session.Config.Machining.PrioritizePartStability;
        set => UpdateConfigGuarded(c => c with { Machining = c.Machining with { PrioritizePartStability = value } });
    }
    public string ToolType
    {
        get => Session.Config.Tool.ToolType;
        set
        {
            if (Gate.IsConfigurationBlocked || Session.IsNcDocument) return;
            var text = value ?? "";
            if (string.IsNullOrWhiteSpace(text))
            {
                Session.SetInputError(nameof(ToolConfig.ToolType), "刀具名称不能为空");
                return;
            }
            Session.SetInputError(nameof(ToolConfig.ToolType), null);
            Session.UpdateConfig(Session.Config with { Tool = Session.Config.Tool with { ToolType = text.Trim() } });
        }
    }
    public string? SelectedSheetContourId
    {
        get => Session.Workpiece.SheetContourId;
        set
        {
            if (Gate.IsConfigurationBlocked || Session.IsNcDocument) return;
            Session.UpdateWorkpiece(Session.Workpiece with { SheetContourId = value });
        }
    }

    // Settings projections
    public string Theme
    {
        get => Store.Theme;
        set
        {
            if (Gate.IsConfigurationBlocked) return;
            var sanitized = (Session.CurrentView with { Theme = value ?? "Default" }).Sanitize().Theme;
            if (Store.Theme == sanitized) return;
            Store.Theme = sanitized;
            Session.CurrentView = Session.CurrentView with { Theme = sanitized };
            TryPersistStore("主题偏好未保存");
            OnPropertyChanged(nameof(Theme));
            OnPropertyChanged(nameof(ThemeIndex));
        }
    }

    public string TaskDirectory => Store.TaskDirectory;
    public string NcDirectory => Store.NcDirectory;
    public bool CanManageSettingsParameters => !Gate.IsConfigurationBlocked && !Session.IsNcDocument;
    public bool CanSaveStartupConfig => CanManageSettingsParameters && !HasReusableConfigurationErrors;
    public bool CanExportReusableConfig => CanManageSettingsParameters && !HasReusableConfigurationErrors;

    public string StartupConfigSummary
    {
        get
        {
            var startup = Store.StartupConfig;
            return $"启动默认 │ {ConfigurationDefaults.Name(startup.Machine.Profile)}\n" +
                   $"板厚 {startup.Machining.BoardThickness:0.###} mm │ {(startup.Machining.ZReference == ZReference.WorkpieceBottom ? "板底 Z0" : "板面 Z0")} │ 安全 Z{startup.Machining.SafeZ:0.###}\n" +
                   FormatLeaveSkinSummary(startup);
        }
    }

    public string SettingsParameterHint => Session.IsNcDocument
        ? "当前为只读 NC。打开 CAD 后可管理加工参数和启动默认值。"
        : Session.IsBusy
            ? "处理完成后可管理参数配置。"
            : HasReusableConfigurationErrors
                ? "当前工艺参数有错误，修正后可导出或保存为启动默认；也可导入或恢复机床内置值。"
                : "导入、恢复或切换机床后需重新生成刀路，可撤销。启动默认不包含本图母板与手动原点，不改变其他任务。";

    public string ParameterSummaryText
    {
        get
        {
            if (HasReusableConfigurationErrors)
                return "请先修正参数中的错误，再查看加工结果。";
            var c = Session.Config;
            var passes = NcGenerator.DepthPasses(c).Count;
            var passText = passes > 1
                ? c.Machining.LeaveSkin > 0 ? $"留皮 {c.Machining.LeaveSkin:0.###} mm │ {passes} 遍" : $"分层 {passes} 遍"
                : "单次最终深度";
            return $"切入 {c.SurfaceZ - c.Machining.CuttingDepth:0.###} mm │ {passText} │ 安全 Z 高出板面 {c.Machining.SafeZ - c.SurfaceZ:0.###} mm";
        }
    }

    public string DepthReferenceText => Session.Config.Machining.ZReference == ZReference.WorkpieceBottom
        ? $"板底 Z0 · 板面 Z{Session.Config.SurfaceZ:0.###}；目标 Z 是绝对工件坐标。"
        : "板面 Z0；目标 Z 是绝对工件坐标，向下为负。";

    public string OriginDescriptionText
    {
        get
        {
            if (IsMultiBoard)
                return "多母板模式：预览合并显示；导出按母板拆分，每个 NC 使用对应母板左下角 G54。";
            if (Session.Config.OriginMode == OriginMode.ToolpathMinimum)
                return "旧版原点随所选刀心路线整体包围框变化。";
            if (ResolveCurrentFixedOrigin() is { } point)
            {
                var sheetDescription = "";
                if (Session.Config.OriginMode == OriginMode.SheetLowerLeft && Session.Document is { } document)
                {
                    var sheet = ToolpathPlanner.ResolveSheetContour(document, Session.Workpiece);
                    sheetDescription = $"母板 {sheet.Id} · {sheet.Bounds.Width:0.###} × {sheet.Bounds.Height:0.###} mm；";
                }
                return sheetDescription + $"G54 对应 CAD ({point.X:0.###}, {point.Y:0.###}) mm；原点不随加工勾选变化。";
            }
            return Session.Config.OriginMode == OriginMode.Manual
                ? "请输入本图的 CAD 原点 X、Y。原点随任务保存。"
                : Session.Document is null
                    ? "打开 CAD 后自动识别唯一明确的矩形母板。"
                    : "未找到匹配母板，请选择矩形轮廓或改用手动原点。";
        }
    }

    public string OutputSummaryText
    {
        get
        {
            if (Session.Document is null) return "尚未打开 CAD 图纸";
            var c = Session.Config;
            var boardSummary = IsMultiBoard ? $" │ {SheetCandidateCount} 块母板" : "";
            return $"{ConfigurationDefaults.Name(c.Machine.Profile)}\n" +
                   $"加工 {IncludedContourCount} 个轮廓{boardSummary} │ T{c.Tool.ToolNumber} / H{c.Tool.LengthOffset} │ 刀径 {c.Tool.Diameter:0.###} mm\n" +
                   $"板面 Z{c.SurfaceZ:0.###} → 最终 Z{c.Machining.CuttingDepth:0.###} mm │ 安全 Z{c.Machining.SafeZ:0.###} mm\n" +
                   FormatLeaveSkinSummary(c);
        }
    }

    public string OutputPathText => Session.Document is null
        ? Store.NcDirectory
        : IsMultiBoard ? Store.NcDirectory : SavePaths.NcPath(Session.SourcePath, Store.NcDirectory);

    public string ExportExplanationText
    {
        get
        {
            if (Session.IsBusy) return "正在处理，请稍候。";
            if (Session.Document is null) return "打开 CAD 图纸并生成刀路后，可导出 NC。";
            if (ValidationErrors.Count > 0) return "加工参数有错误，请在参数栏修正。";
            if (Session.HasStalePlan) return "加工内容已修改，请重新生成刀路。";
            if (Session.IsBatchMode && Session.SelectedBatchProgram is { } selectedBatch)
                return $"当前预览母板 {selectedBatch.SheetContourId}，可播放、复制该板 NC；导出操作仍会输出全部母板。";
            if (Session.IsBatchMode)
                return Session.CanExport
                    ? $"已生成 {Session.BatchResult!.Programs.Length} 个母板程序，将按母板分别导出。"
                    : "当前批量结果有错误，请在加工结果中查看原因。";
            if (Session.Plan is null || Session.NcLines.Count == 0)
                return "尚未生成有效刀路，请点击“生成／更新刀路”。";
            return Session.CanExport ? "当前 NC 已生成，可以直接导出。" : "当前结果有错误，请在加工结果中查看原因。";
        }
    }

    public void SetConfigurationSource(string name, ConversionConfig config, bool resetFollow = true)
    {
        ArgumentNullException.ThrowIfNull(config);
        configurationBaseline = config;
        ConfigurationName = name;
        if (resetFollow)
            FollowToolOffset = config.Tool.ToolNumber == config.Tool.LengthOffset;
        OnPropertyChanged(nameof(IsConfigurationCustomized));
        OnPropertyChanged(nameof(MachineConfigurationSummary));
    }

    public void ApplyImportedPreset(ParameterPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ApplyNamedConfiguration(preset);
        ShowNotice("参数配置已应用", "可使用撤销恢复；需要复用时可在设置中导出参数。", NoticeSeverity.Success);
    }

    private void UpdateConfigGuarded(Func<ConversionConfig, ConversionConfig> updater)
    {
        if (Gate.IsConfigurationBlocked || Session.IsNcDocument) return;
        Session.UpdateConfig(updater(Session.Config));
    }
}
