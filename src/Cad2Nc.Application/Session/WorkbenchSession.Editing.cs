using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Cad2Nc.Application;

public sealed partial class WorkbenchSession
{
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
}
