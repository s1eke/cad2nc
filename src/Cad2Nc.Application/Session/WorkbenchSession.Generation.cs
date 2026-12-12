using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Cad2Nc.Application;

public sealed partial class WorkbenchSession
{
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
}
