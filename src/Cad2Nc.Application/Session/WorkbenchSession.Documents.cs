using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Cad2Nc.Application;

public sealed partial class WorkbenchSession
{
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
}
