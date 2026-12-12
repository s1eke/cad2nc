using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cad2Nc.Application.ViewModels;

/// <summary>
/// Coordinates document, editor, contour and playback state for both workbench layouts.
/// </summary>
public sealed partial class WorkbenchViewModel : ObservableObject, IDisposable
{
    public const string AllLayersLabel = "全部图层";

    private CadDocument? trackedDocument;
    private NcDocument? trackedNcDocument;
    private NcDocument? parameterNcDocument;
    private long diagnosticVersion = -1;
    private NcDocument? diagnosticDocument;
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
        Parameters = new(Session, Gate);
        Parameters.PropertyChanged += ParameterChanged;
        ContourList = new(Session);

        uiState = WorkbenchUiState.Create(Session, 0, 0, null);

        Session.StateCommitted += OnSessionCommitted;
        Session.Playback.PropertyChanged += OnPlaybackPropertyChanged;
        Gate.PropertyChanged += OnGatePropertyChanged;

        SynchronizeFromSession(forceDocumentRefresh: true);
        RefreshPlaybackState();
    }

    public event EventHandler<RecoveryNavigationEventArgs>? RecoveryNavigationRequested;
    public event EventHandler? ContourFilterApplied;

    public bool IsFilteringContours => ContourList.IsFiltering;

    public WorkbenchSession Session { get; }
    public UiInteractionGate Gate { get; }
    public UserStore Store => Session.Store;
    public NcPlaybackController Playback => Session.Playback;

    private bool resettingFilters;
    public ContourListViewModel ContourList { get; }
    public ObservableCollection<ContourRow> FilteredContours => ContourList.FilteredContours;
    public ObservableCollection<string> AvailableLayers => ContourList.AvailableLayers;
    public ObservableCollection<string> SelectedContourIds => ContourList.SelectedContourIds;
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

    public ParameterEditorViewModel Parameters { get; }
    public bool FollowToolOffset { get => Parameters.FollowToolOffset; set => Parameters.FollowToolOffset = value; }
    public bool HasPendingDraft(string field) => Parameters.HasPendingDraft(field);
    public string? GetFieldError(string field) => Parameters.GetFieldError(field);
    public string FormatParameterText(string field, CultureInfo? culture = null) => Parameters.FormatParameterText(field, culture);
    public bool TryCommitParameterText(string field, string? rawText, CultureInfo? culture = null) =>
        Parameters.TryCommitParameterText(field, rawText, culture);
    public bool CommitParameterNumber(string field, double value) => Parameters.CommitParameterNumber(field, value);

    public void ClearPendingDrafts()
    {
        if (!Parameters.HasDrafts) return;
        Parameters.ClearPendingDrafts();
        OnPropertyChanged(nameof(ValidationErrors));
    }

    private void ParameterChanged(object? sender, PropertyChangedEventArgs args) => OnPropertyChanged(args.PropertyName);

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

    public void SetSelectedContours(IEnumerable<string> ids)
    {
        if (!ContourList.Select(ids)) return;
        OnPropertyChanged(nameof(HasSelectedContours));
        NotifySelectionProjections();
        NotifyContourCommandsCanExecuteChanged();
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

        ContourList.RefreshOrder();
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
        ContourList.Reload();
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
        ContourList.Filter(ContourSearchText, SelectedLayerFilter, ShowToolpathOrder);
        ContourFilterApplied?.Invoke(this, EventArgs.Empty);
        NotifySelectionProjections();
        NotifyContourCommandsCanExecuteChanged();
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

    private void RefreshPlaybackState() => PlaybackState = PlaybackViewState.Capture(Session);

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

    private static string FormatLeaveSkinSummary(ConversionConfig config) =>
        config.Machining.LeaveSkin > 0
            ? $"留皮 {config.Machining.LeaveSkin:0.###} mm（2 遍）"
            : config.Machining.LayeredCutting
                ? $"分层下切（单层 {config.Machining.MaxStepDown:0.###} mm）"
                : "不留皮（单遍至最终深度）";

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
        Parameters.PropertyChanged -= ParameterChanged;
        Session.StateCommitted -= OnSessionCommitted;
        Session.Playback.PropertyChanged -= OnPlaybackPropertyChanged;
        Gate.PropertyChanged -= OnGatePropertyChanged;
    }
}
