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
        Diagnostics.CollectionChanged += (_, _) => DiagnosticVersion++;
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
    public long DiagnosticVersion { get; private set; }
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
