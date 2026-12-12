using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cad2Nc.Application.ViewModels;

/// <summary>
/// Single MVVM ViewModel acting as the unified source of truth for both Simple Mode and Advanced Mode.
/// Completely UI-framework independent so all interaction rules, mode parity, parameter validation,
/// and recovery routing are 100% unit-testable without WinUI 3.
/// </summary>
public sealed partial class WorkbenchViewModel : ObservableObject, IDisposable
{
    public const string AllLayersLabel = "全部图层";

    private readonly Dictionary<string, string> pendingDraftTexts = new(StringComparer.Ordinal);
    private readonly HashSet<string> selectedContourIdSet = new(StringComparer.Ordinal);
    private CadDocument? trackedDocument;
    private NcDocument? trackedNcDocument;
    private NcDocument? parameterNcDocument;
    private string diagnosticCacheKey = "";
    private bool returnedFromToolpathOrder;
    private ConversionConfig configurationBaseline;
    private long noticeSequence;
    private bool disposed;

    [ObservableProperty] private AppPage activePage = AppPage.Workbench;
    [ObservableProperty] private TransientNotice? currentNotice;
    [ObservableProperty] private string settingsErrorText = "";
    [ObservableProperty] private bool isResultsDrawerOpen;
    [ObservableProperty] private bool isResultsExpanded;
    [ObservableProperty] private WorkbenchResultRoute activeResultRoute = WorkbenchResultRoute.Diagnostics;
    [ObservableProperty] private bool isSimpleContoursExpanded;
    [ObservableProperty] private bool isSimplePlaybackOpen;
    [ObservableProperty] private string? narrowActivePanel;
    [ObservableProperty] private bool showToolpathOrder;
    [ObservableProperty] private string contourSearchText = "";
    [ObservableProperty] private string selectedLayerFilter = AllLayersLabel;
    [ObservableProperty] private bool followToolOffset = true;
    [ObservableProperty] private string configurationName = UserStore.DefaultPresetName;
    [ObservableProperty] private string? focusRequestedField;
    [ObservableProperty] private WorkbenchUiState uiState;
    [ObservableProperty] private SimpleAlertState simpleAlert = SimpleAlertState.Hidden;
    [ObservableProperty] private PlaybackViewState playbackState = PlaybackViewState.Empty;
    [ObservableProperty] private IReadOnlyList<SheetChoiceItem> sheetChoices = [new(null, "自动识别唯一母板")];
    [ObservableProperty] private IReadOnlyList<GuideCardItem> guideCards = Array.Empty<GuideCardItem>();
    [ObservableProperty] private IReadOnlyList<NcParameterDisplayItem> externalNcParameters = Array.Empty<NcParameterDisplayItem>();

    public WorkbenchViewModel(WorkbenchSession session, UiInteractionGate? gate = null)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Gate = gate ?? new UiInteractionGate();
        Gate.IsSessionBusy = Session.IsBusy;

        configurationBaseline = Session.Config;
        configurationName = ConfigurationDefaults.Name(Session.Config.Machine.Profile) + " │ 启动参数";
        followToolOffset = Session.Config.Tool.ToolNumber == Session.Config.Tool.LengthOffset;

        AvailableLayers.Add(AllLayersLabel);
        uiState = WorkbenchUiState.Create(Session, 0, 0, null);

        Session.StateCommitted += OnSessionCommitted;
        Session.Playback.PropertyChanged += OnPlaybackPropertyChanged;
        Gate.PropertyChanged += OnGatePropertyChanged;

        SynchronizeFromSession(forceDocumentRefresh: true);
        RefreshPlaybackState();
    }

    public event EventHandler<RecoveryNavigationEventArgs>? RecoveryNavigationRequested;
    public event EventHandler? ContourFilterApplied;

    public bool IsFilteringContours { get; private set; }

    public WorkbenchSession Session { get; }
    public UiInteractionGate Gate { get; }
    public UserStore Store => Session.Store;
    public NcPlaybackController Playback => Session.Playback;

    private readonly SnapshotCollection<ContourRow> filtered = [];
    private readonly SnapshotCollection<string> selectedIds = [];
    private bool resettingFilters;
    public ObservableCollection<ContourRow> FilteredContours => filtered;
    public ObservableCollection<string> AvailableLayers { get; } = [];
    public ObservableCollection<string> SelectedContourIds => selectedIds;
    public ObservableCollection<DiagnosticGroupItem> DiagnosticGroups { get; } = [];

    // Document & chrome state
    public bool HasDocument => Session.Document is not null;
    public bool IsNcDocument => Session.IsNcDocument;
    public bool IsBatchMode => Session.IsBatchMode;
    public bool IsDirty => Session.IsDirty;
    public bool IsBusy => Session.IsBusy;
    public string SourcePath => Session.SourcePath;
    public string FileName => Session.FileName;
    public string WindowTitle => $"{Session.FileName} — CAD2NC";
    public string FileHeading => Session.Document is null && !Session.IsNcDocument ? "准备新的加工任务" : Session.FileName;

    public string DocumentTitle => "// " + (Session.IsNcDocument
        ? Session.FileName + " │ 只读 NC"
        : (Session.TaskPath is null
            ? (Session.Document is null ? "未命名任务" : Session.FileName)
            : Path.GetFileNameWithoutExtension(Session.TaskPath))
          + (Session.IsDirty ? " │ 未保存" : ""));

    /// <summary>Structured status text driven by workbench lifecycle phase.</summary>
    public string StatusBarText
    {
        get
        {
            if (Session.IsBusy)
                return UiState.ResultText;
            if (Session.GenerationOutcome is GenerationOutcome.Failed or GenerationOutcome.Canceled)
                return UiState.ResultText;
            return "就绪";
        }
    }

    // Mode state (Single Source of Truth for Simple Mode and Advanced Mode)
    public bool IsAdvancedMode => Store.AdvancedMode;
    public bool IsSimpleMode => !Store.AdvancedMode;
    public string ModeSwitchLabel => IsAdvancedMode ? "返回简单模式" : "高级模式";
    public string ModeIndicatorText => IsAdvancedMode ? "高级模式" : "简单模式";
    public string OpenFileLabel => IsSimpleMode ? "打开图纸" : "打开文件";

    // Contour selection & filtering
    public int IncludedContourCount => Session.Contours.Count(c => c.IsIncluded);
    public int TotalContourCount => Session.Contours.Count;
    public string SelectionSummaryText => $"{IncludedContourCount} / {TotalContourCount} 个轮廓";
    public bool CanEditContours => !Gate.IsConfigurationBlocked && !Session.IsNcDocument && Session.Document is not null;
    public bool HasSelectedContours => SelectedContourIds.Count > 0;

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

    // Draft & Parameter Editing (Unified for Simple Mode and Advanced Mode)

    public bool HasPendingDraft(string field) => pendingDraftTexts.ContainsKey(field);

    public void ClearPendingDrafts()
    {
        if (pendingDraftTexts.Count == 0) return;
        pendingDraftTexts.Clear();
        OnPropertyChanged(nameof(ValidationErrors));
    }

    public string? GetFieldError(string field) =>
        ValidationErrors.TryGetValue(field, out var error) ? error : null;

    public string FormatParameterText(string field, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        if (pendingDraftTexts.TryGetValue(field, out var draft))
            return draft;

        culture ??= CultureInfo.InvariantCulture;
        if (Session.TryGetRejectedNumber(field, out var rejected))
            return double.IsFinite(rejected) ? rejected.ToString("G", culture) : "";

        return field switch
        {
            nameof(ToolConfig.ToolNumber) => Session.Config.Tool.ToolNumber.ToString(culture),
            nameof(ToolConfig.LengthOffset) => Session.Config.Tool.LengthOffset.ToString(culture),
            nameof(ToolConfig.Diameter) => Session.Config.Tool.Diameter.ToString("G", culture),
            nameof(MachiningConfig.SpindleSpeed) => Session.Config.Machining.SpindleSpeed.ToString(culture),
            nameof(MachiningConfig.CuttingFeed) => Session.Config.Machining.CuttingFeed.ToString("G", culture),
            nameof(MachiningConfig.PlungeFeed) => Session.Config.Machining.PlungeFeed.ToString("G", culture),
            nameof(MachiningConfig.CuttingDepth) => Session.Config.Machining.CuttingDepth.ToString("G", culture),
            nameof(MachiningConfig.SafeZ) => Session.Config.Machining.SafeZ.ToString("G", culture),
            nameof(MachiningConfig.MaxStepDown) => Session.Config.Machining.MaxStepDown.ToString("G", culture),
            nameof(MachiningConfig.LeaveSkin) => Session.Config.Machining.LeaveSkin.ToString("0.0", culture),
            nameof(MachiningConfig.EdgeAllowance) => Session.Config.Machining.EdgeAllowance.ToString("G", culture),
            nameof(MachiningConfig.BoardThickness) => Session.Config.Machining.BoardThickness.ToString("G", culture),
            nameof(MachiningConfig.RampLength) => Session.Config.Machining.RampLength.ToString("G", culture),
            nameof(MachiningConfig.RampFeed) => Session.Config.Machining.RampFeed.ToString("G", culture),
            nameof(MachineConfig.ParkX) => Session.Config.Machine.ParkX.ToString("G", culture),
            nameof(MachineConfig.ParkY) => Session.Config.Machine.ParkY.ToString("G", culture),
            nameof(MachineConfig.ParkZ) => Session.Config.Machine.ParkZ.ToString("G", culture),
            "ManualOriginX" => Session.Workpiece.ManualOrigin?.X.ToString("G", culture) ?? "",
            "ManualOriginY" => Session.Workpiece.ManualOrigin?.Y.ToString("G", culture) ?? "",
            _ => ""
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

    // Notice management
    public void ShowNotice(string title, string message, NoticeSeverity severity, string? actionLabel = null, string? actionTarget = null, string? toolTip = null)
    {
        var nextId = Interlocked.Increment(ref noticeSequence);
        CurrentNotice = new TransientNotice(title, message, severity, actionLabel, actionTarget, toolTip, nextId);
        if (ActivePage == AppPage.Settings)
        {
            if (severity is NoticeSeverity.Error or NoticeSeverity.Warning) ReportSettingsError(message);
            else if (severity == NoticeSeverity.Success) ClearSettingsError();
        }
    }

    public void ReportSettingsError(string message) => SettingsErrorText = message ?? "";
    public void ClearSettingsError() => SettingsErrorText = "";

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

    public void SetSelectedContours(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var selection = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (selectedIds.SequenceEqual(selection)) return;
        selectedContourIdSet.Clear();
        selectedContourIdSet.UnionWith(selection);
        foreach (var row in Session.Contours)
            row.IsFocused = selectedContourIdSet.Contains(row.Id);
        selectedIds.Replace(selection);
        OnPropertyChanged(nameof(HasSelectedContours));
        NotifySelectionProjections();
        NotifyContourCommandsCanExecuteChanged();
    }

    [RelayCommand]
    private void DismissNotice() => CurrentNotice = null;

    // Navigation & layout commands
    [RelayCommand]
    private void Navigate(AppPage page)
    {
        ActivePage = page;
    }

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void ToggleMode() => SetAdvancedMode(!IsAdvancedMode);

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void SetAdvancedMode(bool advanced)
    {
        if (Gate.IsConfigurationBlocked) return;
        var changed = Store.AdvancedMode != advanced;
        Store.AdvancedMode = advanced;
        if (changed)
            TryPersistStore("模式偏好未保存");
        NarrowActivePanel = null;
        OnPropertyChanged(nameof(IsAdvancedMode));
        OnPropertyChanged(nameof(IsSimpleMode));
        OnPropertyChanged(nameof(WorkModeIndex));
        OnPropertyChanged(nameof(ModeSwitchLabel));
        OnPropertyChanged(nameof(ModeIndicatorText));
        OnPropertyChanged(nameof(OpenFileLabel));
        NotifyAllCommandsCanExecuteChanged();
    }

    private bool CanToggleMode() => !Gate.IsConfigurationBlocked;

    [RelayCommand]
    private void ToggleResultsDrawer()
    {
        if (IsResultsDrawerOpen)
        {
            CloseResultsDrawer();
        }
        else
        {
            IsResultsDrawerOpen = true;
            if (Session.IsNcDocument || Session.NcLines.Count > 0)
                ActiveResultRoute = WorkbenchResultRoute.Code;
            else
                ActiveResultRoute = UiState.ResultRoute;
        }
    }

    [RelayCommand]
    private void OpenResultsRoute(WorkbenchResultRoute route)
    {
        IsResultsDrawerOpen = true;
        ActiveResultRoute = route;
        ActivePage = AppPage.Workbench;
    }

    [RelayCommand]
    private void CloseResultsDrawer()
    {
        IsResultsDrawerOpen = false;
        IsResultsExpanded = false;
        if (NarrowActivePanel == "results") NarrowActivePanel = null;
    }

    // Undo / Redo commands
    private bool CanExecuteUndo() => Session.CanUndo && !Gate.IsConfigurationBlocked;
    private bool CanExecuteRedo() => Session.CanRedo && !Gate.IsConfigurationBlocked;

    [RelayCommand(CanExecute = nameof(CanExecuteUndo))]
    private void Undo()
    {
        ClearPendingDrafts();
        Session.Undo();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRedo))]
    private void Redo()
    {
        ClearPendingDrafts();
        Session.Redo();
    }

    // Contour selection & action commands
    private bool CanModifySelectedContours() => CanEditContours && SelectedContourIds.Count > 0;
    private bool CanModifyVisibleContours() => CanEditContours && FilteredContours.Count > 0;

    [RelayCommand(CanExecute = nameof(CanModifyVisibleContours))]
    private void IncludeVisibleContours() =>
        Session.SetIncluded(FilteredContours.Select(c => c.Id).ToArray(), true);

    [RelayCommand(CanExecute = nameof(CanModifyVisibleContours))]
    private void ExcludeVisibleContours() =>
        Session.SetIncluded(FilteredContours.Select(c => c.Id).ToArray(), false);

    [RelayCommand(CanExecute = nameof(CanModifyVisibleContours))]
    private void IncludeVisiblePartsOnly() =>
        Session.IncludePartsOnly(FilteredContours.Select(c => c.Id));

    [RelayCommand]
    private void ClearContourFilters()
    {
        resettingFilters = true;
        try
        {
            ContourSearchText = "";
            SelectedLayerFilter = AllLayersLabel;
            ShowToolpathOrder = false;
        }
        finally { resettingFilters = false; }
        ApplyContourFilter();
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedContours))]
    private void IncludeSelectedContours()
    {
        Session.SetIncluded(SelectedContourIds.ToArray(), true);
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedContours))]
    private void ExcludeSelectedContours()
    {
        Session.SetIncluded(SelectedContourIds.ToArray(), false);
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedContours))]
    private void ToggleIncludeSelectedContours()
    {
        var rows = Session.Contours.Where(c => selectedContourIdSet.Contains(c.Id)).ToArray();
        if (rows.Length == 0) return;
        var target = !rows.All(c => c.IsIncluded);
        Session.SetIncluded(rows.Select(c => c.Id), target);
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedContours))]
    private void SetSelectedCutSide(CutSide side)
    {
        Session.SetCutSide(SelectedContourIds.ToArray(), side);
    }

    [RelayCommand(CanExecute = nameof(CanEditContours))]
    private void SelectAllContours()
    {
        SetSelectedContours(FilteredContours.Select(c => c.Id));
    }

    [RelayCommand]
    private void ClearContourSelection()
    {
        SetSelectedContours(Array.Empty<string>());
    }

    // Machine profile & preset commands (guaranteed clean draft reset)
    private bool CanSwitchMachineOrApplyPreset() => !Gate.IsConfigurationBlocked && !Session.IsNcDocument;

    [RelayCommand(CanExecute = nameof(CanSwitchMachineOrApplyPreset))]
    private void SwitchMachineProfile(MachineProfile profile)
    {
        if (profile == Session.Config.Machine.Profile && pendingDraftTexts.Count == 0 && Session.ValidationErrors.Count == 0)
            return;
        var profileConfig = ConfigurationDefaults.ForProfile(profile);
        ApplyNamedConfiguration(new ParameterPreset(ConfigurationDefaults.Name(profile), profileConfig));
        ShowNotice("机床内置参数已应用", "当前任务需重新生成刀路；可使用撤销恢复之前的参数。", NoticeSeverity.Success);
    }

    [RelayCommand(CanExecute = nameof(CanSwitchMachineOrApplyPreset))]
    private void ApplyPreset(ParameterPreset? preset)
    {
        if (preset is null) return;
        ApplyNamedConfiguration(preset);
    }

    [RelayCommand(CanExecute = nameof(CanSwitchMachineOrApplyPreset))]
    private void RestoreDefaults()
    {
        var profile = Session.Config.Machine.Profile;
        var defaults = ConfigurationDefaults.ForProfile(profile);
        ApplyNamedConfiguration(new ParameterPreset(ConfigurationDefaults.Name(profile), defaults));
        ShowNotice("已恢复内置默认参数", "当前任务需重新生成刀路；可使用撤销恢复之前的参数。", NoticeSeverity.Success);
    }

    private void ApplyNamedConfiguration(ParameterPreset preset)
    {
        ClearPendingDrafts();
        configurationBaseline = preset.Config;
        ConfigurationName = preset.Name;
        FollowToolOffset = preset.Config.Tool.ToolNumber == preset.Config.Tool.LengthOffset;
        Session.ApplyPreset(preset.Config);
        OnPropertyChanged(nameof(IsConfigurationCustomized));
        OnPropertyChanged(nameof(MachineConfigurationSummary));
    }

    // Generation & batch selection commands
    private bool CanExecuteGenerate() => Session.CanGenerate && !Gate.IsConfigurationBlocked;

    [RelayCommand(CanExecute = nameof(CanExecuteGenerate))]
    private async Task GenerateAsync()
    {
        try
        {
            await Session.GenerateAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            ShowNotice("生成失败", error.Message, NoticeSeverity.Error);
        }
    }

    private bool CanExecuteCancel() => Session.IsBusy;

    [RelayCommand(CanExecute = nameof(CanExecuteCancel))]
    private void CancelOperation() => Session.Cancel();

    [RelayCommand]
    private void SelectBatchProgram(string? sheetContourId)
    {
        if (!Session.IsBatchMode) return;
        Session.SelectBatchProgram(sheetContourId);
    }

    // Playback commands
    private bool CanExecutePlayback() => Session.CanPlay;

    [RelayCommand(CanExecute = nameof(CanExecutePlayback))]
    private void TogglePlayback()
    {
        if (Playback.IsPlaying) Playback.Pause();
        else Playback.Play();
    }

    [RelayCommand(CanExecute = nameof(CanExecutePlayback))]
    private void ResetPlayback() => Playback.Reset();

    [RelayCommand]
    private void SetPlaybackSpeed(double speed)
    {
        if (double.IsFinite(speed) && speed is >= 0.25 and <= 10)
            Playback.SetSpeed(speed);
    }

    // Settings commands
    [RelayCommand(CanExecute = nameof(CanSaveStartupConfig))]
    private void SaveStartupConfig()
    {
        try
        {
            Store.SaveStartupConfig(Session.Config);
            OnPropertyChanged(nameof(StartupConfigSummary));
            ShowNotice("启动默认已保存", "后续新建会话将使用当前加工参数。", NoticeSeverity.Success);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowNotice("启动默认未保存", error.Message, NoticeSeverity.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void UpdateTaskDirectory(string? directory)
    {
        try
        {
            Store.UpdateTaskDirectory(directory);
            OnPropertyChanged(nameof(TaskDirectory));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowNotice("任务目录未保存", error.Message, NoticeSeverity.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleMode))]
    private void UpdateNcDirectory(string? directory)
    {
        try
        {
            Store.UpdateNcDirectory(directory);
            OnPropertyChanged(nameof(NcDirectory));
            OnPropertyChanged(nameof(OutputPathText));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowNotice("NC 目录未保存", error.Message, NoticeSeverity.Error);
        }
    }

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

    // Partial property change hooks
    partial void OnActivePageChanged(AppPage value)
    {
        OnPropertyChanged(nameof(IsWorkbenchPage));
        OnPropertyChanged(nameof(IsGuidePage));
        OnPropertyChanged(nameof(IsSettingsPage));
        if (value == AppPage.Guide)
            GuideCards = BuildGuideCards();
    }
    partial void OnIsResultsDrawerOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(SimplePreviewNcLabel));
    }
    partial void OnIsSimpleContoursExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(SimpleContourToggleArrow));
        OnPropertyChanged(nameof(ShowSimpleContourPicker));
    }
    partial void OnShowToolpathOrderChanged(bool value)
    {
        if (value && !Session.CanExport)
        {
            ShowToolpathOrder = false;
            return;
        }
        returnedFromToolpathOrder = false;
        ApplyContourFilter();
        OnPropertyChanged(nameof(IsAllContoursMode));
        OnPropertyChanged(nameof(ContourListCountText));
    }
    partial void OnContourSearchTextChanged(string value) => ApplyContourFilter();
    partial void OnSelectedLayerFilterChanged(string value) => ApplyContourFilter();
    partial void OnSettingsErrorTextChanged(string value) => OnPropertyChanged(nameof(HasSettingsError));
    partial void OnFollowToolOffsetChanged(bool value)
    {
        if (!value || Gate.IsConfigurationBlocked || Session.IsNcDocument) return;
        pendingDraftTexts.Remove(nameof(ToolConfig.LengthOffset));
        Session.SetInputError(nameof(ToolConfig.LengthOffset), null);
        if (Session.Config.Tool.LengthOffset != Session.Config.Tool.ToolNumber)
            Session.UpdateConfig(Session.Config with { Tool = Session.Config.Tool with { LengthOffset = Session.Config.Tool.ToolNumber } });
    }

    private void UpdateConfigGuarded(Func<ConversionConfig, ConversionConfig> updater)
    {
        if (Gate.IsConfigurationBlocked || Session.IsNcDocument) return;
        Session.UpdateConfig(updater(Session.Config));
    }

    private void TryPersistStore(string failureTitle)
    {
        try { Store.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { ShowNotice(failureTitle, error.Message, NoticeSeverity.Warning); }
    }

    private void OnSessionCommitted(object? sender, EventArgs e)
    {
        if (disposed) return;
        Gate.IsSessionBusy = Session.IsBusy;
        SynchronizeFromSession(forceDocumentRefresh: false);
    }

    private void OnPlaybackPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (disposed || e.PropertyName is nameof(NcPlaybackController.PositionSeconds)
            or nameof(NcPlaybackController.Progress) or nameof(NcPlaybackController.CanPlay)) return;
        RefreshPlaybackState();
        if (e.PropertyName == nameof(NcPlaybackController.Frame))
        {
            OnPropertyChanged(nameof(PlaybackProgressPercent));
            OnPropertyChanged(nameof(PlaybackStatusText));
            OnPropertyChanged(nameof(PlaybackPositionText));
            return;
        }
        NotifyPlaybackProjections();
        TogglePlaybackCommand.NotifyCanExecuteChanged();
        ResetPlaybackCommand.NotifyCanExecuteChanged();
    }

    private void OnGatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (disposed || e.PropertyName != nameof(UiInteractionGate.IsConfigurationBlocked)) return;
        SyncContoursEditable();
        OnPropertyChanged(nameof(CanEditContours));
        OnPropertyChanged(nameof(AreParametersEnabled));
        OnPropertyChanged(nameof(CanEditOriginMode));
        OnPropertyChanged(nameof(CanSelectSheetContour));
        OnPropertyChanged(nameof(CanBatchExport));
        OnPropertyChanged(nameof(CanSaveTask));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanCopyNc));
        OnPropertyChanged(nameof(CanPrintLabels));
        OnPropertyChanged(nameof(CanEditSettingsPreferences));
        OnPropertyChanged(nameof(CanManageSettingsParameters));
        OnPropertyChanged(nameof(CanSaveStartupConfig));
        OnPropertyChanged(nameof(CanExportReusableConfig));
        OnPropertyChanged(nameof(SimpleHeroActionEnabled));
        OnPropertyChanged(nameof(CanExecuteSimpleRegenerate));
        NotifyAllCommandsCanExecuteChanged();
    }

    private void SyncContoursEditable()
    {
        var editable = CanEditContours;
        foreach (var row in Session.Contours)
            row.IsEditable = editable;
    }

    private void SynchronizeFromSession(bool forceDocumentRefresh)
    {
        var documentChanged = forceDocumentRefresh || !ReferenceEquals(trackedDocument, Session.Document);
        var ncChanged = forceDocumentRefresh || !ReferenceEquals(trackedNcDocument, Session.NcDocument);

        if (ncChanged)
        {
            trackedNcDocument = Session.NcDocument;
            if (Session.IsNcDocument)
            {
                ActivePage = AppPage.Workbench;
                IsResultsDrawerOpen = true;
                IsResultsExpanded = !Session.CanPlay;
                ActiveResultRoute = WorkbenchResultRoute.Code;
                NarrowActivePanel = "results";
                ClearPendingDrafts();
            }
        }

        if (documentChanged)
        {
            trackedDocument = Session.Document;
            ClearPendingDrafts();
            SetSelectedContours(Array.Empty<string>());
            if (Session.Document is not null)
            {
                ActivePage = AppPage.Workbench;
                IsResultsDrawerOpen = false;
                IsResultsExpanded = false;
                ShowToolpathOrder = false;
                IsSimplePlaybackOpen = false;
                NarrowActivePanel = null;
            }
            RebuildLayersAndSheetChoices();
            ClearContourFilters();
        }

        if (ShowToolpathOrder && !Session.CanExport)
        {
            returnedFromToolpathOrder = true;
            ShowToolpathOrder = false;
        }
        else if (Session.CanExport)
        {
            returnedFromToolpathOrder = false;
        }

        UpdateContourOrderLabels();
        SyncContoursEditable();
        if (ShowToolpathOrder && Session.CanExport)
            ApplyContourFilter();

        RebuildDiagnosticGroups();
        RebuildExternalNcParameters();

        var occurrences = DiagnosticGroups.Sum(group => group.OccurrenceCount);
        var highest = DiagnosticGroups.Count == 0
            ? (DiagnosticSeverity?)null
            : DiagnosticGroups.Max(group => group.Severity);
        UiState = WorkbenchUiState.Create(Session, DiagnosticGroups.Count, occurrences, highest);
        SimpleAlert = BuildSimpleAlertState();
        if (ActivePage == AppPage.Guide)
            GuideCards = BuildGuideCards();
        RefreshPlaybackState();

        NotifySessionProjections();
        NotifyExtendedProjections();
        NotifyAllCommandsCanExecuteChanged();
    }

    private void UpdateContourOrderLabels()
    {
        var orders = Session.CanExport && Session.Plan is { } plan
            ? plan.Toolpaths.Select((path, index) => (path.ContourId, Order: index + 1))
                .GroupBy(item => item.ContourId)
                .ToDictionary(group => group.Key, group => group.Min(item => item.Order), StringComparer.Ordinal)
            : new Dictionary<string, int>(StringComparer.Ordinal);
        var layerCount = Session.CanExport && Session.Plan is { } exportedPlan
            ? NcGenerator.DepthPasses(exportedPlan.Config).Count
            : 0;
        foreach (var row in Session.Contours)
            row.ToolpathOrderText = orders.TryGetValue(row.Id, out var order)
                ? $"#{order:D2} │ {layerCount} 遍"
                : "";
    }

    private void RebuildExternalNcParameters()
    {
        var document = Session.NcDocument;
        if (ReferenceEquals(document, parameterNcDocument)) return;
        parameterNcDocument = document;
        if (document is null)
        {
            ExternalNcParameters = Array.Empty<NcParameterDisplayItem>();
            return;
        }
        var rows = document.Parameters.Select(p => new NcParameterDisplayItem(p.Name, $"{p.Value} │ 第 {p.LineIndex + 1} 行")).ToList();
        rows.Insert(0, new("文本编码", document.EncodingName));
        rows.Insert(1, new("控制器", "机型未确认，按源码中的 G/M 指令解析"));
        if (document.PlaybackError is { } error) rows.Insert(2, new("仅文本", error));
        if (document.Program?.Bounds is { } bounds)
        {
            rows.Add(new("X 范围", $"{bounds.MinX:0.###} ～ {bounds.MaxX:0.###} mm"));
            rows.Add(new("Y 范围", $"{bounds.MinY:0.###} ～ {bounds.MaxY:0.###} mm"));
            rows.Add(new("Z 范围", bounds.MinZ is { } minZ && bounds.MaxZ is { } maxZ ? $"{minZ:0.###} ～ {maxZ:0.###} mm（已知位置）" : "未指定"));
        }
        rows.Add(new("刀具直径／材料／留量／实际安全高度", "未提供；不能由程序坐标可靠还原"));
        rows.Add(new("坐标说明", "显示程序编写的工件坐标，不模拟机床偏置表或刀长表"));
        ExternalNcParameters = rows.AsReadOnly();
    }

    private void RebuildLayersAndSheetChoices()
    {
        AvailableLayers.Clear();
        AvailableLayers.Add(AllLayersLabel);
        foreach (var layer in Session.Contours.Select(c => c.Layer).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            AvailableLayers.Add(layer);

        var choices = new List<SheetChoiceItem> { new(null, "自动识别唯一母板") };
        if (Session.Document is { } document)
        {
            choices.AddRange(document.Contours
                .Where(ToolpathPlanner.IsSheetRectangle)
                .OrderByDescending(x => x.Area)
                .Select(x => new SheetChoiceItem(x.Id, $"{x.Id} · {x.Bounds.Width:0.###} × {x.Bounds.Height:0.###} mm · {x.Layer}")));
        }
        SheetChoices = choices.AsReadOnly();
    }

    public void ApplyContourFilter()
    {
        if (resettingFilters) return;
        var query = ContourSearchText.Trim();
        var layer = SelectedLayerFilter;
        var filterByLayer = !string.IsNullOrEmpty(layer) && !string.Equals(layer, AllLayersLabel, StringComparison.Ordinal);

        IEnumerable<ContourRow> rows = Session.Contours.Where(row =>
            (!filterByLayer || string.Equals(row.Layer, layer, StringComparison.Ordinal)) &&
            (string.IsNullOrEmpty(query) ||
             row.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Layer.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.SizeText.Contains(query, StringComparison.OrdinalIgnoreCase)));

        if (ShowToolpathOrder && Session.CanExport && Session.Plan is { } plan)
        {
            var order = plan.Toolpaths
                .Select((path, index) => (path.ContourId, index))
                .GroupBy(x => x.ContourId)
                .ToDictionary(group => group.Key, group => group.Min(x => x.index), StringComparer.Ordinal);
            rows = rows.Where(row => order.ContainsKey(row.Id)).OrderBy(row => order[row.Id]);
        }

        IsFilteringContours = true;
        try
        {
            filtered.Replace(rows.ToArray());
        }
        finally
        {
            IsFilteringContours = false;
        }

        ContourFilterApplied?.Invoke(this, EventArgs.Empty);
        NotifySelectionProjections();
        NotifyContourCommandsCanExecuteChanged();
    }

    private void RebuildDiagnosticGroups()
    {
        var key = string.Join("\n", Session.Diagnostics.Select(d => $"{d.Code}|{d.Severity}|{d.ContourId}|{d.Count}|{d.Message}"))
            + "|NC|" + Session.NcDocument?.SourcePath + Session.NcDocument?.PlaybackError
            + string.Join("\n", Session.NcDocument?.Notices.Select(n => $"{n.LineIndex}|{n.Message}") ?? []);
        if (key == diagnosticCacheKey) return;
        diagnosticCacheKey = key;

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

    private IReadOnlyList<GuideCardItem> BuildGuideCards()
    {
        var c = Session.Config;
        var current = Session.Document is not null;
        var actionEnabled = !Session.IsBusy;
        var origin = current && Session.Plan is { } p && !Session.HasStalePlan
            ? $"G54 对应 CAD ({p.Origin.X:0.###}, {p.Origin.Y:0.###}) mm"
            : OriginDescriptionText;

        return
        [
            new(1, "TOOL & OFFSET", "刀号与刀长补偿",
                "刀号 T 用于选择机床刀具，H 用于调用刀长补偿表；两者可以不同。请对照实际装刀和补偿表设置。“H 跟随刀号”只帮助输入，不读取机床。",
                current ? $"T{c.Tool.ToolNumber} / H{c.Tool.LengthOffset}" : null, nameof(ToolConfig.ToolNumber), current, actionEnabled),
            new(2, "DIAMETER & ALLOWANCE", "刀具直径与封边吃料",
                "刀径应与实际刀具一致，用于计算刀心路线。封边吃料让外侧零件成品边内缩、内孔成品边外扩，再计算刀具半径补偿。刀路始终由软件预先补偿；宝元 LNC 现场格式不输出 G40，通用 Fanuc 旧版保留 G40，任何模式都不能再叠加 G41/G42。",
                current ? $"刀径 {c.Tool.Diameter:0.###} mm │ 封边吃料 {c.Machining.EdgeAllowance:0.###} mm" : null, nameof(ToolConfig.Diameter), current, actionEnabled),
            new(3, "SPEED & FEED", "转速、进给与方向",
                "主轴转速、切削进给和下刀进给应结合刀具、材料与机床能力设置。主轴旋转方向和轮廓走刀方向分别设置；软件数值校验不代表工艺适合具体机床。",
                current ? $"主轴 {c.Machining.SpindleSpeed} r/min │ 切削 {c.Machining.CuttingFeed:0.###} mm/min │ 下刀 {c.Machining.PlungeFeed:0.###} mm/min" : null, nameof(MachiningConfig.SpindleSpeed), current, actionEnabled),
            new(4, "MACHINE & WORKPIECE", "机床配置与工件",
                "宝元配置以板底／垫板上表面为 Z0，默认板厚 17 mm；通用 Fanuc 旧版以板面为 Z0。切换机床会应用内置参数，可撤销。板厚、Z 基准、原点、刀具和机床输出均可单独调整。启动默认值在设置中保存，每份任务保留自己的参数与母板原点。",
                current ? ConfigurationDefaults.Name(c.Machine.Profile) + $" │ 板厚 {c.Machining.BoardThickness:0.###} mm" : null, nameof(MachineConfig.Profile), current, actionEnabled),
            new(5, "DEPTH & SKIN", "深度与留皮",
                "目标 Z 是绝对工件坐标。留皮厚度大于 0 时，先完成所有路线的留皮层，再完成最终层；留皮为 0 时按当前机床配置的默认深度策略加工。板底 Z0、板厚 17 mm 时，目标 Z−0.10 表示切穿后再下切 0.1 mm；留皮 0.5 mm 时留皮层位于 Z0.5，最终层位于 Z−0.1。",
                current ? $"板面 Z{c.SurfaceZ:0.###} → 目标 Z{c.Machining.CuttingDepth:0.###} mm │ {FormatLeaveSkinSummary(c)}" : null, nameof(MachiningConfig.CuttingDepth), current, actionEnabled),
            new(6, "RAMP ENTRY", "斜向下刀",
                "斜坡沿补偿后的闭合刀心路线逐渐下降；跨过顶点继续，短轮廓可绕行多圈。到达目标 Z 后再完整走一圈，使入口段也加工到底。分层时从上一层深度开始下一段斜坡。斜坡长度与进给可以调整，也可选择垂直下刀。",
                current ? (c.Machining.EntryMode == EntryMode.Ramp ? $"斜坡 {c.Machining.RampLength:0.###} mm │ {c.Machining.RampFeed:0.###} mm/min" : "垂直下刀") : null, nameof(MachiningConfig.EntryMode), current, actionEnabled),
            new(7, "SAFE Z & FIXTURE", "安全高度与装夹",
                "安全高度是相对工件 Z0 的抬刀位置，应高于空移途中工件、压板和夹具。软件不知道现场装夹高度，也不检测夹具碰撞。",
                current ? $"安全高度 Z{c.Machining.SafeZ:0.###} mm" : null, nameof(MachiningConfig.SafeZ), current, actionEnabled),
            new(8, "ORIGIN & UNITS", "工件原点与图纸单位",
                "宝元默认使用指定母板左下角作为 G54 X0/Y0，也可填写 CAD 原点坐标；这两种原点不随加工轮廓勾选变化。旧版模式使用所选刀心路线整体包围框左下角。母板默认不参与切割，补偿刀路可以出现负 X/Y。图纸单位未声明时按毫米读取并提示；外部 NC 按自身程序坐标显示。",
                origin, nameof(ConversionConfig.OriginMode), current, actionEnabled),
            new(9, "CONTROLLER OUTPUT", "控制器与机床适配",
                "机床输出可配置单独 T 刀号或 T + M06、程序外框、结束停车位置和 M17。停车位置使用工件坐标，先抬 Z 再移 XY，期间保留刀长补偿。宝元 M17 沿用现场样例，未推断具体功能。预览展示编程轨迹和停车运动，未模拟 M17、换刀内部动作、机床偏置表或材料切除。",
                null, nameof(MachineConfig.ToolChange), current, actionEnabled)
        ];
    }

    private void RefreshPlaybackState()
    {
        var program = Playback.Program;
        var duration = program?.DurationSeconds ?? 0;
        PlaybackState = new PlaybackViewState(
            CanPlay: Session.CanPlay,
            IsPlaying: Playback.IsPlaying,
            PositionSeconds: Playback.PositionSeconds,
            DurationSeconds: duration,
            Progress: Playback.Progress,
            Speed: Playback.Speed,
            PositionText: FormatClock(Playback.PositionSeconds),
            DurationText: FormatClock(duration),
            CurrentLineIndex: Playback.Frame?.Motion.LineIndex);
    }

    private Point2? ResolveCurrentFixedOrigin()
    {
        if (IsMultiBoard) return null;
        if (Session.Config.OriginMode == OriginMode.Manual)
            return Session.Workpiece.ManualOrigin is { } point && double.IsFinite(point.X) && double.IsFinite(point.Y) ? point : null;
        if (Session.Config.OriginMode != OriginMode.SheetLowerLeft || Session.Document is not { } document) return null;
        try
        {
            var sheet = ToolpathPlanner.ResolveSheetContour(document, Session.Workpiece);
            return new Point2(sheet.Bounds.MinX, sheet.Bounds.MinY);
        }
        catch (Exception e) when (e is ToolpathGenerationException or ArgumentException)
        {
            return null;
        }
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

    private static string FormatLeaveSkinSummary(ConversionConfig config) =>
        config.Machining.LeaveSkin > 0
            ? $"留皮 {config.Machining.LeaveSkin:0.###} mm（2 遍）"
            : config.Machining.LayeredCutting
                ? $"分层下切（单层 {config.Machining.MaxStepDown:0.###} mm）"
                : "不留皮（单遍至最终深度）";

    private static string FormatClock(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return "00:00";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private void NotifySessionProjections()
    {
        foreach (var name in new[]
        {
            nameof(HasDocument), nameof(IsNcDocument), nameof(IsBatchMode), nameof(IsDirty), nameof(IsBusy),
            nameof(SourcePath), nameof(FileName), nameof(WindowTitle), nameof(FileHeading), nameof(DocumentTitle),
            nameof(StatusBarText), nameof(IncludedContourCount), nameof(TotalContourCount), nameof(SelectionSummaryText),
            nameof(CanEditContours), nameof(Config), nameof(Workpiece), nameof(ValidationErrors), nameof(InspectionItems),
            nameof(SheetCandidateCount), nameof(IsMultiBoard), nameof(IsConfigurationCustomized), nameof(MachineConfigurationSummary),
            nameof(HasReusableConfigurationErrors), nameof(AreParametersEnabled), nameof(CanEditOriginMode),
            nameof(CanSelectSheetContour), nameof(CanOpenResults), nameof(CanBatchExport), nameof(CanSaveTask),
            nameof(CanExport), nameof(CanCopyNc), nameof(MachineProfile), nameof(ZReference), nameof(OriginMode),
            nameof(EntryMode), nameof(ToolChangeMode), nameof(SpindleDirection), nameof(CutDirection),
            nameof(UseProgramEnvelope), nameof(ParkAtEnd), nameof(EmitM17), nameof(LayeredCutting),
            nameof(PrioritizePartStability), nameof(ToolType), nameof(SelectedSheetContourId),
            nameof(CanManageSettingsParameters), nameof(CanSaveStartupConfig), nameof(CanExportReusableConfig),
            nameof(StartupConfigSummary), nameof(SettingsParameterHint), nameof(ParameterSummaryText),
            nameof(DepthReferenceText), nameof(OriginDescriptionText), nameof(OutputSummaryText),
            nameof(OutputPathText), nameof(ExportExplanationText)
        })
        {
            OnPropertyChanged(name);
        }
    }

    private void NotifyAllCommandsCanExecuteChanged()
    {
        ToggleModeCommand.NotifyCanExecuteChanged();
        SetAdvancedModeCommand.NotifyCanExecuteChanged();
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        SwitchMachineProfileCommand.NotifyCanExecuteChanged();
        ApplyPresetCommand.NotifyCanExecuteChanged();
        RestoreDefaultsCommand.NotifyCanExecuteChanged();
        GenerateCommand.NotifyCanExecuteChanged();
        CancelOperationCommand.NotifyCanExecuteChanged();
        TogglePlaybackCommand.NotifyCanExecuteChanged();
        ResetPlaybackCommand.NotifyCanExecuteChanged();
        SaveStartupConfigCommand.NotifyCanExecuteChanged();
        UpdateTaskDirectoryCommand.NotifyCanExecuteChanged();
        UpdateNcDirectoryCommand.NotifyCanExecuteChanged();
        RecoverSimpleAlertToAdvancedCommand.NotifyCanExecuteChanged();
        NotifyContourCommandsCanExecuteChanged();
    }

    private void NotifyContourCommandsCanExecuteChanged()
    {
        IncludeVisibleContoursCommand.NotifyCanExecuteChanged();
        ExcludeVisibleContoursCommand.NotifyCanExecuteChanged();
        IncludeVisiblePartsOnlyCommand.NotifyCanExecuteChanged();
        IncludeSelectedContoursCommand.NotifyCanExecuteChanged();
        ExcludeSelectedContoursCommand.NotifyCanExecuteChanged();
        ToggleIncludeSelectedContoursCommand.NotifyCanExecuteChanged();
        SetSelectedCutSideCommand.NotifyCanExecuteChanged();
        SelectAllContoursCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Session.StateCommitted -= OnSessionCommitted;
        Session.Playback.PropertyChanged -= OnPlaybackPropertyChanged;
        Gate.PropertyChanged -= OnGatePropertyChanged;
    }
}
