using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Cad2Nc.Application;

public enum GenerationOutcome { Idle, Running, Succeeded, Failed, Canceled, Superseded }

public sealed class ContourRow : ObservableObject
{
    public Contour Contour { get; }
    public string Id => Contour.Id;
    public string Layer => Contour.Layer;
    public double Area => Contour.Area;
    public bool IsOuterCandidate => Contour.IsOuterCandidate;
    public string SizeText => $"{Contour.Bounds.Width:0.###} × {Contour.Bounds.Height:0.###} mm";
    private bool included;
    private CutSide side;
    private bool focused;
    private bool editable = true;
    private string toolpathOrderText = "";
    public bool IsIncluded { get => included; set => SetProperty(ref included, value); }
    public CutSide Side { get => side; set => SetProperty(ref side, value); }
    public bool IsFocused { get => focused; set => SetProperty(ref focused, value); }
    public bool IsEditable { get => editable; set => SetProperty(ref editable, value); }
    public string ToolpathOrderText { get => toolpathOrderText; set => SetProperty(ref toolpathOrderText, value ?? ""); }
    public ContourRow(Contour contour, ContourSelection selection)
    { Contour = contour; included = selection.Included; side = selection.Side; }
}

/// <summary>A UI-independent editing session. Only results for the current revision can be exported.</summary>
public sealed partial class WorkbenchSession : ObservableObject, IDisposable
{
    private const int MaxUndoDepth = 100;

    private readonly ICadImporter importer;
    private readonly MachiningCoordinator coordinator;
    private readonly Func<string, CancellationToken, Task<NcDocument>> ncReader;
    private readonly UndoHistory<EditSnapshot> history = new(MaxUndoDepth, EditSnapshotComparer.Instance);
    private readonly InputValidationTracker validation = new();
    private readonly List<Diagnostic> taskDiagnostics = new();

    private CancellationTokenSource? operation;
    private long operationId;
    private long revision;
    private bool suppressEdits;
    private bool busy;
    private bool loadingFile;
    private bool saving;
    private bool exporting;
    private bool disposed;
    private string status = "打开 DWG / DXF 设置加工，或打开 NC 查看程序";
    private ConversionConfig config;
    private WorkpieceSetup workpiece = new();
    private ViewState view;
    private NcProgramResult? nc;
    private BatchNcGenerationResult? batchResult;
    private bool batchResultCurrent;
    private BatchNcProgram? selectedBatchProgram;
    private GenerationOutcome generationOutcome;

    public WorkbenchSession(UserStore? store = null, ICadImporter? importer = null,
        Func<PlanningRequest, CancellationToken, Task<ToolpathPlan>>? planner = null,
        Func<string, CancellationToken, Task<NcDocument>>? ncReader = null,
        Func<string, ConversionConfig, NcPlaybackProgram>? generatedParser = null)
    {
        Store = store ?? new();
        this.importer = importer ?? new CadImporter(ImportOptions.Interactive());
        coordinator = new MachiningCoordinator(planner, generatedParser);
        this.ncReader = ncReader ?? NcDocumentReader.ReadAsync;
        config = Store.StartupConfig;
        view = Store.LastView with { Theme = Store.Theme };
        history.Reset(Capture());
        if (Store.LoadWarning is { } warning)
            Diagnostics.Add(new("settings.load", warning, DiagnosticSeverity.Information));
    }

    public UserStore Store { get; }
    public NcPlaybackController Playback { get; } = new();
    public string? PlaybackError { get; private set; }
    public CadDocument? Document { get; private set; }
    public CadImportSummary? ImportSummary { get; private set; }
    public NcDocument? NcDocument { get; private set; }
    public bool IsNcDocument => NcDocument is not null;
    public ToolpathPlan? Plan { get; private set; }
    private EditSnapshot? plannedInputs;

    public string DescribeStalePlan()
    {
        if (!HasStalePlan) return "";
        if (plannedInputs is not { } previous) return "刀路无效，请核对诊断与加工设置。";
        var changes = new List<string>();
        var before = previous.Config;
        var now = Config;
        if (previous.Selection.Count != selectionSnapshot.Count ||
            !previous.Selection.All(p => selectionSnapshot.TryGetValue(p.Key, out var value) && value == p.Value))
            changes.Add("加工轮廓或补偿侧");
        if (before.Tool != now.Tool) changes.Add("刀具");
        if (before.Machine != now.Machine) changes.Add("机床设置");
        if (previous.Workpiece != Workpiece || before.OriginMode != now.OriginMode) changes.Add("母板或原点");
        if (before.Machining.BoardThickness != now.Machining.BoardThickness) changes.Add("板厚");
        if (before.Machining.CuttingDepth != now.Machining.CuttingDepth || before.Machining.ZReference != now.Machining.ZReference)
            changes.Add("最终 Z 或基准");
        if (before.Machining with { BoardThickness = now.Machining.BoardThickness, CuttingDepth = now.Machining.CuttingDepth,
            ZReference = now.Machining.ZReference } != now.Machining) changes.Add("加工参数");
        if (ValidationErrors.Count > 0) changes.Add("未通过校验的输入");
        return changes.Count == 0 ? "旧程序已停用，请重新生成刀路。" : $"{string.Join("、", changes)}已变化，旧程序已停用。";
    }
    public BatchNcGenerationResult? BatchResult => batchResult;
    public BatchNcProgram? SelectedBatchProgram => selectedBatchProgram;
    public string? SelectedBatchSheetId => selectedBatchProgram?.SheetContourId;
    public bool IsBatchMode => batchResult is not null;
    private readonly SnapshotCollection<ContourRow> contours = [];
    private ImmutableDictionary<string, ContourSelection> selectionSnapshot = ImmutableDictionary<string, ContourSelection>.Empty;
    public ObservableCollection<ContourRow> Contours => contours;
    public long InclusionVersion { get; private set; }

    // One notification for consumers that need a coherent state (including derived commands).
    public event EventHandler? StateCommitted;
    public event EventHandler? LayoutChanged;
    public ObservableCollection<Diagnostic> Diagnostics { get; } = [];
    public IReadOnlyList<string> NcLines { get; private set; } = Array.Empty<string>();
    public ConversionConfig Config => config;
    public WorkpieceSetup Workpiece => workpiece;
    /// <summary>Returns the current per-contour machining choices for batch operations.</summary>
    public IReadOnlyDictionary<string, ContourSelection> CurrentSelection => Selection();
    public string? TaskPath { get; private set; }
    public string SourcePath => NcDocument?.SourcePath ?? Document?.SourcePath ?? "";
    public string FileName => string.IsNullOrEmpty(SourcePath) ? "未打开文件" : Path.GetFileName(SourcePath);

    public NcProgramResult? CurrentProgram => selectedBatchProgram?.Result ?? nc;
    public string NcCode => NcDocument?.Code ?? CurrentProgram?.MachineCode ?? "";

    public long Revision => revision;
    public GenerationOutcome GenerationOutcome
    {
        get => generationOutcome;
        private set => SetProperty(ref generationOutcome, value);
    }
    public string Status { get => status; private set => SetProperty(ref status, value); }
    public bool IsBusy { get => busy; private set { if (SetProperty(ref busy, value)) NotifyAvailability(); } }

    // Kept for callers compiled against the former checklist. Review is now optional and read-only.
    public bool RequiresUnitsConfirmation => false;
    public bool RequiresDiagnosticsConfirmation => false;
    public bool UnitsConfirmed { get => true; set { } }
    public bool DiagnosticsConfirmed { get => true; set { } }

    public bool CanUndo => !IsBusy && history.CanUndo;
    public bool CanRedo => !IsBusy && history.CanRedo;
    public bool IsDirty => Document is not null && history.IsDirty;
    public bool HasStalePlan =>
        (Plan is not null && (Plan.Revision != revision || nc is null)) ||
        (batchResult is not null && (!batchResultCurrent || batchResult.Programs.IsDefaultOrEmpty ||
            batchResult.Programs.Any(program => program.Plan.Revision != revision)));
    private PlanningCapacity? capacity;
    private ImmutableDictionary<string, ContourSelection>? countedSelection;
    private ImmutableArray<BoardSelectionCount> boardCounts = [];

    public ImmutableArray<BoardSelectionCount> BoardCounts
    {
        get
        {
            if (capacity is null) return [];
            if (!ReferenceEquals(countedSelection, selectionSnapshot))
            {
                boardCounts = capacity.Count(selectionSnapshot);
                countedSelection = selectionSnapshot;
            }
            return boardCounts;
        }
    }

    public string? CapacityError => BoardCounts.FirstOrDefault(b => b.ExceedsLimit) is { } board
        ? $"{board.Description}，超出单板轮廓上限，请减少勾选。" : null;
    public bool CanGenerate => !IsBusy && Document is not null && Contours.Any(c => c.IsIncluded) && ValidationErrors.Count == 0 && CapacityError is null;
    public bool CanSaveTask => !IsBusy && !saving && Document is not null && ValidationErrors.Count == 0;
    public bool CanPlay => !IsBusy && !HasStalePlan && (!IsBatchMode || selectedBatchProgram is not null) && Playback.CanPlay;
    public bool CanCopy => !IsBusy && (IsNcDocument || (CanExport && (!IsBatchMode || selectedBatchProgram is not null)));
    public bool CanExport => !IsBusy && !exporting && Document is not null && !HasStalePlan && ValidationErrors.Count == 0
        && ((Plan is not null && nc is not null) || (batchResultCurrent && batchResult?.Succeeded == true))
        && Contours.Any(c => c.IsIncluded) && !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)
        && !Document.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    public IReadOnlyList<Contour> SheetCandidates => validation.GetSheetCandidates(Document);
    public IReadOnlyDictionary<string, string> ValidationErrors => validation.GetValidationErrors(Document, Config, Workpiece);

    public ViewState CurrentView
    {
        get => view;
        set
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(value);
            var sanitized = value.Sanitize();
            var previous = view;
            if (!SetProperty(ref view, sanitized)) return;
            Store.LastView = view;
            // Pan and zoom already update the canvas. Do not rebuild its scene or the sidebars.
            if (sanitized != (previous with { CenterX = sanitized.CenterX, CenterY = sanitized.CenterY,
                    Scale = sanitized.Scale, HasViewport = sanitized.HasViewport }))
                LayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void UpdateConfig(ConversionConfig value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(value);
        ValidateFiniteDoubles(value);
        if (value == config) return;
        var changedOrigin = config.OriginMode != value.OriginMode;
        if (changedOrigin && config.OriginMode == OriginMode.Manual)
            validation.ClearManualOriginDrafts();
        config = value;
        validation.InvalidateValidationCache();
        Store.LastConfig = value;
        EnsureSheetSetup(changedOrigin);
        OnPropertyChanged(nameof(Config));
        CommitEdit();
    }

    public void UpdateWorkpiece(WorkpieceSetup value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(value);
        if (value.ManualOrigin is { } origin && (!double.IsFinite(origin.X) || !double.IsFinite(origin.Y)))
            throw new ArgumentException("手动原点须为有限坐标", nameof(value));
        var hadDraftErrors = validation.HasManualOriginDraftErrors;
        if (value == workpiece && !hadDraftErrors) return;
        var changedSheet = workpiece.SheetContourId != value.SheetContourId;
        validation.ClearManualOriginDrafts();
        workpiece = value;
        validation.InvalidateValidationCache();
        if (changedSheet) ExcludeSheet();
        OnPropertyChanged(nameof(Workpiece));
        CommitEdit();
    }

    public void UpdateManualOriginCoordinate(string field, double value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var updatedWorkpiece = workpiece;
        if (!validation.UpdateManualOriginCoordinate(field, value, ref updatedWorkpiece))
            return;
        workpiece = updatedWorkpiece;
        validation.InvalidateValidationCache();
        OnPropertyChanged(nameof(Workpiece));
        CommitEdit();
    }

    private void EnsureSheetSetup(bool exclude = false)
    {
        if (Document is null || Config.OriginMode != OriginMode.SheetLowerLeft) return;
        if (workpiece.SheetContourId is null)
        {
            var candidates = SheetCandidates;
            if (candidates.Count == 1)
            {
                workpiece = workpiece with { SheetContourId = candidates[0].Id };
                validation.InvalidateValidationCache();
                exclude = true;
            }
        }
        if (exclude) ExcludeSheet();
        OnPropertyChanged(nameof(Workpiece));
    }

    private void ExcludeSheet()
    {
        if (Config.OriginMode != OriginMode.SheetLowerLeft || Workpiece.SheetContourId is null) return;
        var previous = suppressEdits;
        suppressEdits = true;
        try
        {
            foreach (var row in Contours.Where(c => c.Id == Workpiece.SheetContourId))
                row.IsIncluded = false;
        }
        finally { suppressEdits = previous; }
    }

    public bool TryGetRejectedNumber(string field, out double value) => validation.TryGetRejectedNumber(field, out value);

    public void SetInputError(string field, string? error, double? rejectedValue = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!validation.SetInputError(field, error, rejectedValue)) return;
        CommitEdit();
    }

    public void RestoreDefaults() => ApplyPreset(ConfigurationDefaults.ForProfile(Config.Machine.Profile));

    public void ApplyPreset(ConversionConfig value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(value);
        value.Validate();
        validation.ClearAll();
        var changedOrigin = config.OriginMode != value.OriginMode;
        config = value;
        validation.InvalidateValidationCache();
        Store.LastConfig = value;
        EnsureSheetSetup(changedOrigin);
        var previousRevision = revision;
        OnPropertyChanged(nameof(Config));
        CommitEdit();
        // Explicit import/reset must invalidate even when the imported numbers equal the current values.
        if (revision == previousRevision)
        {
            revision++;
            Invalidate("加工参数已应用，请重新生成刀路");
        }
    }

    public void SetIncluded(IEnumerable<string> ids, bool included)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(ids);
        Batch(ids, row => row.IsIncluded = included);
    }

    public void IncludePartsOnly(IEnumerable<string> ids)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(ids);
        Batch(ids, row => row.IsIncluded = !row.IsOuterCandidate);
    }

    public void SetCutSide(IEnumerable<string> ids, CutSide side)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(ids);
        if (!Enum.IsDefined(side)) throw new ArgumentException("加工侧无效");
        Batch(ids, row => row.Side = side);
    }

    private void Batch(IEnumerable<string> ids, Action<ContourRow> action)
    {
        var set = ids.ToHashSet();
        suppressEdits = true;
        try { foreach (var row in Contours.Where(c => set.Contains(c.Id))) action(row); }
        finally { suppressEdits = false; }
        CommitEdit();
    }

    public void Undo()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!CanUndo) return;
        if (history.TryUndo(Capture(), out var restored))
            Restore(restored);
    }

    public void Redo()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!CanRedo) return;
        if (history.TryRedo(Capture(), out var restored))
            Restore(restored);
    }

    private void Restore(EditSnapshot snapshot)
    {
        suppressEdits = true;
        try
        {
            config = snapshot.Config;
            workpiece = snapshot.Workpiece;
            validation.Restore(snapshot.InputErrors, snapshot.RejectedNumbers);
            foreach (var row in Contours)
                if (snapshot.Selection.TryGetValue(row.Id, out var selection))
                {
                    row.IsIncluded = selection.Included;
                    row.Side = selection.Side;
                }
        }
        finally { suppressEdits = false; }

        Store.LastConfig = config;
        history.SyncCurrent(Capture());
        revision++;
        OnPropertyChanged(nameof(Config));
        OnPropertyChanged(nameof(Workpiece));
        Invalidate("编辑已恢复，请重新生成刀路");
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ContourRow row || e.PropertyName is not (nameof(ContourRow.IsIncluded) or nameof(ContourRow.Side))) return;
        if (e.PropertyName == nameof(ContourRow.IsIncluded)) InclusionVersion++;
        selectionSnapshot = selectionSnapshot.SetItem(row.Id, new ContourSelection(row.IsIncluded, row.Side));
        CommitEdit();
    }

    private void CommitEdit()
    {
        if (suppressEdits) return;
        var current = Capture();
        if (!history.Record(current))
        {
            NotifyAvailability();
            return;
        }
        revision++;
        Invalidate("设置已修改，刀路待更新");
    }

    private void Invalidate(string message)
    {
        if (IsNcDocument)
        {
            Status = "加工参数已更新；当前 NC 文件保持只读";
            OnPropertyChanged(nameof(Revision));
            NotifyAvailability();
            return;
        }
        var superseded = generationOutcome != global::Cad2Nc.Application.GenerationOutcome.Idle;
        ClearNc();
        ResetDiagnostics();
        if (Plan is not null || batchResult is not null)
            Diagnostics.Add(new("plan.stale", "画布显示上次生成的结果，请根据当前设置重新生成刀路。", DiagnosticSeverity.Information));
        if (superseded) GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Superseded;
        Status = message;
        OnPropertyChanged(nameof(NcLines));
        OnPropertyChanged(nameof(Revision));
        NotifyAvailability();
    }

    private void ClearNc()
    {
        generationId++;
        nc = null;
        batchResultCurrent = false;
        selectedBatchProgram = null;
        NcLines = Array.Empty<string>();
        PlaybackError = null;
        Playback.Clear();
        OnPropertyChanged(nameof(PlaybackError));
        OnPropertyChanged(nameof(CurrentProgram));
        OnPropertyChanged(nameof(NcCode));
        OnPropertyChanged(nameof(NcLines));
        OnPropertyChanged(nameof(SelectedBatchProgram));
        OnPropertyChanged(nameof(SelectedBatchSheetId));
    }

    public Task LoadCadAsync(string path) => ImportAsync(path, false, null);
    public Task LoadTaskAsync(string taskPath, string? relocatedSource = null) => ImportAsync(taskPath, true, relocatedSource);

    private (CancellationTokenSource Cts, CancellationToken Token, long Serial) BeginFileOpen(string message)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var supersedesGeneration = !loadingFile && generationOutcome == global::Cad2Nc.Application.GenerationOutcome.Running;
        var cts = new CancellationTokenSource();
        var previous = operation;
        operation = cts;
        previous?.Cancel();
        var token = cts.Token;
        var serial = ++operationId;
        if (supersedesGeneration) GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Superseded;
        loadingFile = true;
        Playback.Pause();
        IsBusy = true;
        Status = message;
        return (cts, token, serial);
    }

    private void ReplaceDocument()
    {
        revision++;
        Document = null;
        ImportSummary = null;
        countedSelection = null;
        capacity = null;
        boardCounts = [];
        NcDocument = null;
        Plan = null;
        plannedInputs = null;
        batchResult = null;
        batchResultCurrent = false;
        workpiece = new();
        validation.ClearAll();
        validation.InvalidateDocumentCaches();
        ClearNc();
        OnPropertyChanged(nameof(BatchResult));
        OnPropertyChanged(nameof(IsBatchMode));
        GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Idle;
        TaskPath = null;
        history.Reset(null);
        taskDiagnostics.Clear();
        ClearRows();
        Diagnostics.Clear();
    }

    private async Task ImportAsync(string path, bool isTask, string? relocatedSource)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var (cts, token, serial) = BeginFileOpen(isTask ? "正在打开加工任务…" : "正在读取 CAD 并识别闭合轮廓…");
        try
        {
            TaskFile? task = null;
            string? taskPath = null;
            var source = path;
            if (isTask)
            {
                task = await Task.Run(() => TaskStorage.Read(path), token);
                token.ThrowIfCancellationRequested();
                if (serial != operationId) return;
                taskPath = Path.GetFullPath(path);
                source = relocatedSource is null ? TaskStorage.ResolveSource(taskPath, task) : Path.GetFullPath(relocatedSource);
                if (!File.Exists(source)) throw new SourceFileMissingException(source);
            }
            var result = await importer.LoadAsync(source, token);
            var membership = result.Document.Contours.Count(c => c.IsOuterCandidate) > 1
                ? await Task.Run(() => new PlanningCapacity(result.Document, token), token)
                : new PlanningCapacity(result.Document, token);
            token.ThrowIfCancellationRequested();
            if (serial != operationId) return;
            ReplaceDocument();
            Document = result.Document;
            ImportSummary = result.Summary;
            capacity = membership;
            TaskPath = taskPath;
            if (task is not null) config = task.Config;
            validation.InvalidateDocumentCaches();
            view = (Store.LastView with { HasViewport = false, Theme = Store.Theme }).Sanitize();
            Store.LastView = view;
            var selection = Document.DefaultSelection;
            var savedContours = task?.Contours.ToDictionary(c => c.Id, StringComparer.Ordinal);
            bool taskMatches = task is not null && task.SourceHash == Document.SourceHash
                && task.Contours.Length == Document.Contours.Length
                && Document.Contours.All(c => savedContours!.TryGetValue(c.Id, out var saved) && saved.Fingerprint == c.Fingerprint);
            if (taskMatches)
            {
                selection = task!.Contours.ToImmutableDictionary(c => c.Id, c => new ContourSelection(c.Included, c.Side));
                workpiece = task.Workpiece;
            }
            selectionSnapshot = selection;
            var rows = new List<ContourRow>(Document.Contours.Length);
            foreach (var contour in Document.Contours)
            {
                var row = new ContourRow(contour, selection[contour.Id]);
                row.PropertyChanged += RowChanged;
                rows.Add(row);
            }
            contours.Replace(rows);
            EnsureSheetSetup(!taskMatches);
            if (task is not null && !taskMatches)
                taskDiagnostics.Add(new("task.source_changed", "图纸内容或轮廓标识已变化，已重置加工选择、加工侧和本图原点。", DiagnosticSeverity.Warning));

            var snapshot = Capture();
            var relocated = task is not null && taskPath is not null &&
                !TaskStorage.ResolveSource(taskPath, task).Equals(Document.SourcePath, StringComparison.OrdinalIgnoreCase);
            history.Reset(snapshot, taskMatches && !relocated ? snapshot : null);
            ResetDiagnostics();
            Store.LastConfig = config;
            Store.TouchRecent(taskPath ?? source);
            Status = $"已读取 {Contours.Count} 个轮廓，请设置加工范围与参数";
            NotifyDocument();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (serial == operationId) Status = "已取消打开，保留原有内容";
        }
        catch (Exception e)
        {
            if (serial != operationId) return;
            Status = $"打开失败，保留原有内容：{e.Message}";
            throw;
        }
        finally
        {
            if (serial == operationId) { loadingFile = false; IsBusy = false; }
            if (ReferenceEquals(operation, cts)) operation = null;
            cts.Dispose();
        }
    }

    public async Task LoadNcAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var (cts, token, serial) = BeginFileOpen("正在读取并解析 NC 程序…");
        try
        {
            var document = await ncReader(path, token);
            token.ThrowIfCancellationRequested();
            if (serial != operationId) return;
            ReplaceDocument();
            NcDocument = document;
            NcLines = document.Lines;
            PlaybackError = document.PlaybackError;
            if (document.Program is not null) Playback.Load(document.Program);
            view = (Store.LastView with { HasViewport = false, Theme = Store.Theme }).Sanitize();
            Store.LastView = view;
            history.Reset(Capture());
            Store.TouchRecent(document.SourcePath);
            Status = document.PlaybackError is null
                ? "NC 程序已打开，可查看参数与轨迹"
                : "NC 程序已打开，部分指令无法播放；可查看原文与解析提示";
            OnPropertyChanged(nameof(PlaybackError));
            NotifyDocument();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (serial == operationId) Status = "已取消打开，保留原有内容";
        }
        catch (Exception e)
        {
            if (serial != operationId) return;
            Status = $"NC 文件打开失败，保留原有内容：{e.Message}";
            throw;
        }
        finally
        {
            if (serial == operationId) { loadingFile = false; IsBusy = false; }
            if (ReferenceEquals(operation, cts)) operation = null;
            cts.Dispose();
        }
    }

    public async Task GenerateAsync()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!CanGenerate) throw new InvalidOperationException("请先导入图纸、选择轮廓并修正参数");
        var cts = new CancellationTokenSource();
        var previous = operation;
        operation = cts;
        previous?.Cancel();
        var token = cts.Token;
        var serial = ++operationId;
        loadingFile = false;
        var document = Document!;
        var selection = Selection();
        var request = new PlanningRequest(document, Config, selection, revision, Workpiece);
        var multiBoard = SheetCandidates.Count > 1;
        ClearNc();
        GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Running;
        IsBusy = true;
        Status = "正在计算成品边与刀心路线…";
        ResetDiagnostics();
        OnPropertyChanged(nameof(NcLines));
        try
        {
            if (multiBoard)
            {
                // A machine operation owns one board, so every generated program
                // uses its board lower-left G54 regardless of the single-board
                // origin mode that was previously selected in the task.
                var batchConfig = Config with { OriginMode = OriginMode.SheetLowerLeft };
                var batch = await coordinator.GenerateBatchAsync(document, batchConfig, selection, request.Revision, token);
                token.ThrowIfCancellationRequested();
                if (IsSuperseded(serial, request.Revision, request.Document.SourceHash))
                {
                    MarkSupersededIfCurrent(serial);
                    return;
                }
                if (!batch.Succeeded)
                {
                    var (message, batchErrors) = MachiningCoordinator.FormatBatchFailure(batch);
                    throw new ToolpathGenerationException(message, batchErrors);
                }
                ApplyBatchSuccess(batch);
                return;
            }

            var output = await coordinator.GenerateSingleAsync(
                request,
                token,
                () => !IsSuperseded(serial, request.Revision, request.Document.SourceHash));
            token.ThrowIfCancellationRequested();
            if (IsSuperseded(serial, request.Revision, request.Document.SourceHash))
            {
                MarkSupersededIfCurrent(serial);
                return;
            }

            batchResult = null;
            batchResultCurrent = false;
            Plan = output.Plan;
            plannedInputs = Capture();
            nc = output;
            NcLines = output.Lines;
            PlaybackError = null;
            Playback.Load(output.Playback);
            OnPropertyChanged(nameof(PlaybackError));
            OnPropertyChanged(nameof(BatchResult));
            OnPropertyChanged(nameof(IsBatchMode));
            Diagnostics.Clear();
            foreach (var diagnostic in Document!.Diagnostics.Concat(output.Plan.Diagnostics).Concat(taskDiagnostics).Distinct())
                Diagnostics.Add(diagnostic);
            GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Succeeded;
            Status = "刀路已生成，可预览、播放、复制和保存 NC";
            OnPropertyChanged(nameof(Plan));
            OnPropertyChanged(nameof(NcLines));
            OnPropertyChanged(nameof(CurrentProgram));
            OnPropertyChanged(nameof(NcCode));
            NotifyAvailability();
        }
        catch (OperationCanceledException) when (IsSuperseded(serial, request.Revision, request.Document.SourceHash) && !token.IsCancellationRequested)
        {
            MarkSupersededIfCurrent(serial);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (serial == operationId)
            {
                ClearNc();
                ResetDiagnostics();
                if (Plan is not null || batchResult is not null)
                    Diagnostics.Add(new("plan.stale", "画布显示上次生成的结果，请根据当前设置重新生成刀路。", DiagnosticSeverity.Information));
                GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Canceled;
                Status = "已取消生成，当前结果不可导出";
                OnPropertyChanged(nameof(NcLines));
                OnPropertyChanged(nameof(Revision));
                NotifyAvailability();
            }
        }
        catch (Exception e)
        {
            if (IsSuperseded(serial, request.Revision, request.Document.SourceHash))
            {
                MarkSupersededIfCurrent(serial);
                return;
            }
            ClearNc();
            GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Failed;
            Status = "生成失败，请检查诊断";
            if (e is ToolpathGenerationException { Diagnostics.IsEmpty: false } failure)
                foreach (var diagnostic in failure.Diagnostics) Diagnostics.Add(diagnostic);
            else
                Diagnostics.Add(new("plan.failed", e.Message, DiagnosticSeverity.Error));
            OnPropertyChanged(nameof(NcLines));
            NotifyAvailability();
            throw;
        }
        finally
        {
            if (serial == operationId) IsBusy = false;
            if (ReferenceEquals(operation, cts)) operation = null;
            cts.Dispose();
        }
    }

    public void Cancel()
    {
        if (disposed || !IsBusy || operation is null) return;
        operation.Cancel();
        if (!loadingFile)
        {
            revision++;
            ClearNc();
        }
        Status = "正在取消，等待当前处理阶段结束…";
        OnPropertyChanged(nameof(NcLines));
        NotifyAvailability();
    }

    public async Task SaveTaskAsync(string path)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (saving) throw new InvalidOperationException("任务正在保存，请稍候");
        if (Document is null || IsBusy) throw new InvalidOperationException("当前没有可保存的任务");
        if (ValidationErrors.Count > 0) throw new InvalidOperationException("请先修正参数再保存任务");
        var document = Document;
        var settings = Config;
        var setup = Workpiece;
        var effectiveSettings = SheetCandidates.Count > 1 && settings.OriginMode == OriginMode.Manual && setup.ManualOrigin is null
            ? settings with { OriginMode = OriginMode.SheetLowerLeft }
            : settings;
        var selection = Selection();
        var savedView = view;
        var savedSnapshot = Capture();
        saving = true;
        NotifyAvailability();
        try
        {
            await Task.Run(() => TaskStorage.Save(path, document, effectiveSettings, selection, savedView, setup));
            if (ReferenceEquals(Document, document))
            {
                TaskPath = Path.GetFullPath(path);
                history.MarkSaved(savedSnapshot);
                Store.TouchRecent(TaskPath);
                Status = "任务已保存";
                OnPropertyChanged(nameof(TaskPath));
                OnPropertyChanged(nameof(IsDirty));
            }
        }
        finally
        {
            saving = false;
            NotifyAvailability();
        }
    }

    public async Task ExportNcAsync(string path)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (exporting) throw new InvalidOperationException("正在导出 NC，请稍候");
        if (!CanExport) throw new InvalidOperationException("当前刀路尚未生成、已过期或存在需要修正的错误");
        if (IsBatchMode || Plan is null)
            throw new InvalidOperationException("当前为多母板批量结果，请使用批量导出 NC");
        var document = Document!;
        var plan = Plan;
        var expectedRevision = revision;
        var request = new PlanningRequest(document, Config, Selection(), expectedRevision, Workpiece);
        if (plan.Fingerprint != request.Fingerprint || plan.Revision != expectedRevision)
            throw new InvalidOperationException("参数版本已变化，请重新生成");

        exporting = true;
        NotifyAvailability();
        try
        {
            await MachiningCoordinator.WriteSingleNcAsync(path, nc!);
            if (ReferenceEquals(Document, document) && revision == expectedRevision)
                Status = $"已导出 {Path.GetFileName(path)}";
        }
        finally
        {
            exporting = false;
            NotifyAvailability();
        }
    }

    /// <summary>Generates one independently validated NC program for each detected motherboard.</summary>
    public async Task<BatchNcGenerationResult> GenerateBatchAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Document is null || IsBusy) throw new InvalidOperationException("请先导入图纸并等待当前操作完成");
        if (ValidationErrors.Count > 0) throw new InvalidOperationException("请先修正参数再批量生成 NC");
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previous = operation;
        operation = cts;
        previous?.Cancel();
        var token = cts.Token;
        var serial = ++operationId;
        loadingFile = false;
        var document = Document;
        var settings = Config with { OriginMode = OriginMode.SheetLowerLeft };
        var selection = Selection();
        var expectedRevision = revision;

        ClearNc();
        GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Running;
        IsBusy = true;
        Status = "正在生成多母板刀路…";
        ResetDiagnostics();
        OnPropertyChanged(nameof(NcLines));

        try
        {
            var result = await coordinator.GenerateBatchAsync(document, settings, selection, expectedRevision, token);
            token.ThrowIfCancellationRequested();
            if (serial != operationId || !ReferenceEquals(document, Document) || expectedRevision != revision)
            {
                MarkSupersededIfCurrent(serial);
                throw new OperationCanceledException("图纸或参数已变化，批量结果已丢弃");
            }

            if (result.Succeeded)
            {
                ApplyBatchSuccess(result);
            }
            else
            {
                batchResult = result;
                batchResultCurrent = false;
                Plan = null;
                var (_, batchErrors) = MachiningCoordinator.FormatBatchFailure(result);
                Diagnostics.Clear();
                foreach (var diagnostic in Document!.Diagnostics.Concat(result.Diagnostics).Concat(batchErrors).Concat(taskDiagnostics).Distinct())
                    Diagnostics.Add(diagnostic);
                GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Failed;
                Status = "多母板刀路生成失败，请检查诊断";
                OnPropertyChanged(nameof(BatchResult));
                OnPropertyChanged(nameof(IsBatchMode));
                OnPropertyChanged(nameof(Plan));
                NotifyAvailability();
            }

            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (serial == operationId)
            {
                ClearNc();
                ResetDiagnostics();
                if (Plan is not null || batchResult is not null)
                    Diagnostics.Add(new("plan.stale", "画布显示上次生成的结果，请根据当前设置重新生成刀路。", DiagnosticSeverity.Information));
                GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Canceled;
                Status = "已取消生成，当前结果不可导出";
                OnPropertyChanged(nameof(NcLines));
                OnPropertyChanged(nameof(Revision));
                NotifyAvailability();
            }
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (serial == operationId && ReferenceEquals(document, Document) && expectedRevision == revision)
            {
                ClearNc();
                GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Failed;
                Status = "生成失败，请检查诊断";
                if (e is ToolpathGenerationException { Diagnostics.IsEmpty: false } failure)
                    foreach (var diagnostic in failure.Diagnostics) Diagnostics.Add(diagnostic);
                else
                    Diagnostics.Add(new("plan.failed", e.Message, DiagnosticSeverity.Error));
                OnPropertyChanged(nameof(NcLines));
                NotifyAvailability();
            }
            throw;
        }
        finally
        {
            if (serial == operationId) IsBusy = false;
            if (ReferenceEquals(operation, cts)) operation = null;
            cts.Dispose();
        }
    }

    /// <summary>Writes all validated motherboard programs into a directory.</summary>
    public Task<ImmutableArray<string>> ExportBatchNcAsync(string directory, CancellationToken cancellationToken = default) =>
        ExportBatchAsync(directory, null, cancellationToken);

    public Task<ImmutableArray<string>> ExportReviewedBatchAsync(BatchExportManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!CanExport || !ReferenceEquals(manifest.Batch, batchResult))
            throw new InvalidOperationException("当前刀路已变化，请重新生成并核对导出清单。");
        return ExportBatchAsync(manifest.DirectoryPath, manifest, cancellationToken);
    }

    private async Task<ImmutableArray<string>> ExportBatchAsync(string directory, BatchExportManifest? reviewed, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (exporting) throw new InvalidOperationException("正在导出 NC，请稍候");

        exporting = true;
        NotifyAvailability();
        try
        {
            var result = reviewed?.Batch ?? (IsBatchMode && batchResultCurrent && batchResult?.Succeeded == true
                && Document is not null && !HasStalePlan && ValidationErrors.Count == 0
                ? batchResult
                : await GenerateBatchAsync(cancellationToken));
            var document = Document;
            var expectedRevision = revision;
            var paths = reviewed is null
                ? await MachiningCoordinator.WriteBatchNcAsync(directory, result, cancellationToken)
                : await Task.Run(() => BatchNcGenerator.Write(reviewed), cancellationToken);
            if (ReferenceEquals(Document, document) && revision == expectedRevision)
                Status = $"已导出 {paths.Length} 个 NC 文件";
            return paths;
        }
        finally
        {
            exporting = false;
            NotifyAvailability();
        }
    }

    /// <summary>Selects one generated motherboard program for NC preview and playback.</summary>
    public void SelectBatchProgram(string? sheetContourId)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!IsBatchMode || batchResult is null)
        {
            if (sheetContourId is not null) throw new InvalidOperationException("当前没有可选的多母板结果");
            return;
        }

        BatchNcProgram? selected = null;
        if (sheetContourId is not null)
        {
            if (HasStalePlan) throw new InvalidOperationException("多母板结果已过期，请重新生成刀路");
            selected = batchResult.Programs.FirstOrDefault(program =>
                string.Equals(program.SheetContourId, sheetContourId, StringComparison.Ordinal));
            if (selected is null) throw new ArgumentException($"未找到母板 {sheetContourId} 的 NC 程序", nameof(sheetContourId));
        }

        if (ReferenceEquals(selectedBatchProgram, selected)) return;
        Playback.Pause();
        selectedBatchProgram = selected;
        NcLines = selected is null ? Array.Empty<string>() : selected.Result.Lines;
        PlaybackError = null;
        if (selected is null) Playback.Clear();
        else Playback.Load(selected.Playback);
        Status = selected is null ? "已显示全部母板静态预览" : $"已选择母板 {selected.SheetContourId}，可预览并播放 NC";
        OnPropertyChanged(nameof(SelectedBatchProgram));
        OnPropertyChanged(nameof(SelectedBatchSheetId));
        OnPropertyChanged(nameof(NcLines));
        OnPropertyChanged(nameof(CurrentProgram));
        OnPropertyChanged(nameof(NcCode));
        OnPropertyChanged(nameof(PlaybackError));
        NotifyAvailability();
    }

    private void ApplyBatchSuccess(BatchNcGenerationResult batch)
    {
        batchResult = batch;
        batchResultCurrent = true;
        plannedInputs = Capture();
        Plan = null;
        Diagnostics.Clear();
        foreach (var diagnostic in Document!.Diagnostics.Concat(batch.Diagnostics).Concat(taskDiagnostics).Distinct())
            Diagnostics.Add(diagnostic);
        GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Succeeded;
        Status = $"已生成 {batch.Programs.Length} 个母板刀路，可预览并拆分导出 NC";
        OnPropertyChanged(nameof(BatchResult));
        OnPropertyChanged(nameof(IsBatchMode));
        OnPropertyChanged(nameof(Plan));
        OnPropertyChanged(nameof(CurrentProgram));
        OnPropertyChanged(nameof(NcCode));
        NotifyAvailability();
    }

    private bool IsSuperseded(long serial, long expectedRevision, string expectedSourceHash) =>
        serial != operationId || expectedRevision != revision || Document?.SourceHash != expectedSourceHash;

    private void MarkSupersededIfCurrent(long serial)
    {
        if (serial != operationId) return;
        GenerationOutcome = global::Cad2Nc.Application.GenerationOutcome.Superseded;
        Status = "设置已变化，计算结果已丢弃，请重新生成";
    }

    private static void ValidateFiniteDoubles(ConversionConfig value)
    {
        if (value.Tool is null || value.Machining is null || value.Machine is null)
            throw new ArgumentException("配置对象不完整", nameof(value));
        if (!double.IsFinite(value.Tool.Diameter) ||
            !double.IsFinite(value.Machining.CuttingFeed) ||
            !double.IsFinite(value.Machining.CuttingDepth) ||
            !double.IsFinite(value.Machining.EdgeAllowance) ||
            !double.IsFinite(value.Machining.SafeZ) ||
            !double.IsFinite(value.Machining.PlungeFeed) ||
            !double.IsFinite(value.Machining.MaxStepDown) ||
            !double.IsFinite(value.Machining.LeaveSkin) ||
            !double.IsFinite(value.Machining.BoardThickness) ||
            !double.IsFinite(value.Machining.RampLength) ||
            !double.IsFinite(value.Machining.RampFeed) ||
            !double.IsFinite(value.Machine.ParkX) ||
            !double.IsFinite(value.Machine.ParkY) ||
            !double.IsFinite(value.Machine.ParkZ))
            throw new ArgumentException("配置参数须为有限数值", nameof(value));
    }

    private ImmutableDictionary<string, ContourSelection> Selection() => selectionSnapshot;

    private EditSnapshot Capture() => new(
        config,
        workpiece,
        Selection(),
        validation.SnapshotErrors(),
        validation.SnapshotRejectedNumbers());

    private void ResetDiagnostics()
    {
        Diagnostics.Clear();
        if (Document is not null)
            foreach (var diagnostic in Document.Diagnostics) Diagnostics.Add(diagnostic);
        foreach (var diagnostic in taskDiagnostics) Diagnostics.Add(diagnostic);
    }

    private void ClearRows()
    {
        foreach (var row in Contours) row.PropertyChanged -= RowChanged;
        selectionSnapshot = ImmutableDictionary<string, ContourSelection>.Empty;
        contours.Replace([]);
    }

    private void NotifyAvailability()
    {
        foreach (var name in new[]
        {
            nameof(CanGenerate), nameof(CanSaveTask), nameof(CanExport), nameof(CanCopy), nameof(CanPlay),
            nameof(BoardCounts), nameof(CapacityError), nameof(CanUndo), nameof(CanRedo), nameof(IsDirty), nameof(HasStalePlan), nameof(ValidationErrors),
            nameof(InspectionItems), nameof(PendingInspectionCount), nameof(DiagnosticsConfirmed)
        })
        {
            OnPropertyChanged(name);
        }
        StateCommitted?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyDocument()
    {
        foreach (var name in new[]
        {
            nameof(Document), nameof(NcDocument), nameof(IsNcDocument), nameof(Plan), nameof(Config),
            nameof(Workpiece), nameof(NcLines), nameof(NcCode), nameof(TaskPath), nameof(FileName),
            nameof(SourcePath), nameof(CurrentView), nameof(SheetCandidates),
            nameof(RequiresUnitsConfirmation), nameof(RequiresDiagnosticsConfirmation), nameof(Revision)
        })
        {
            OnPropertyChanged(name);
        }
        NotifyAvailability();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ++operationId;
        var active = operation;
        operation = null;
        active?.Cancel();
        Playback.Clear();
        ClearRows();
    }

    private sealed record EditSnapshot(
        ConversionConfig Config,
        WorkpieceSetup Workpiece,
        ImmutableDictionary<string, ContourSelection> Selection,
        ImmutableDictionary<string, string> InputErrors,
        ImmutableDictionary<string, double> RejectedNumbers);

    private sealed class EditSnapshotComparer : IEqualityComparer<EditSnapshot>
    {
        public static EditSnapshotComparer Instance { get; } = new();

        public bool Equals(EditSnapshot? a, EditSnapshot? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null) return false;
            return a.Config == b.Config
                && a.Workpiece == b.Workpiece
                && a.Selection.Count == b.Selection.Count
                && a.Selection.All(p => b.Selection.TryGetValue(p.Key, out var other) && p.Value == other)
                && a.InputErrors.Count == b.InputErrors.Count
                && a.InputErrors.All(p => b.InputErrors.TryGetValue(p.Key, out var other) && p.Value == other)
                && a.RejectedNumbers.Count == b.RejectedNumbers.Count
                && a.RejectedNumbers.All(p => b.RejectedNumbers.TryGetValue(p.Key, out var other) && p.Value.Equals(other));
        }

        public int GetHashCode(EditSnapshot obj) => HashCode.Combine(obj.Config, obj.Workpiece, obj.Selection.Count, obj.InputErrors.Count, obj.RejectedNumbers.Count);
    }
}
