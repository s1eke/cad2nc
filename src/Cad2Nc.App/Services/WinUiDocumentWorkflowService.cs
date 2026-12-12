using System.ComponentModel;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using Microsoft.UI.Xaml.Controls;

namespace Cad2Nc.App.Services;

/// <summary>
/// Platform workflow service for file open/save/export, unified batch NC export,
/// reusable parameter config I/O, settings directory actions, and unsaved-changes confirmation.
/// All operations are gated through <see cref="UiInteractionGate"/>.
/// </summary>
internal sealed class WinUiDocumentWorkflowService(
    WorkbenchViewModel viewModel,
    WinUiFileDialogService dialogs,
    FileOpenGate openGate,
    Action commitPendingInputs)
{
    private WorkbenchSession Session => viewModel.Session;
    private UiInteractionGate Gate => viewModel.Gate;

    public async Task OpenWithPickerAsync(bool task)
    {
        if (!Gate.CanOpenFile || !openGate.TryBegin()) { ShowOpenInProgress(); return; }
        using var openLease = Gate.TryEnter(UiInteractionScope.FileOpen);
        try
        {
            var path = task ? await dialogs.PickOpenAsync(".json") : await dialogs.PickOpenAsync(".dwg", ".dxf", ".nc");
            if (path is null) return;
            var request = FileOpenRequest.FromPaths([path], allowTask: task);
            if (!request.IsValid) { viewModel.ShowNotice("文件未打开", request.Error!, NoticeSeverity.Warning); return; }
            await OpenConfirmedAsync(request);
        }
        finally { openGate.Complete(); }
    }

    public async Task RequestOpenAsync(FileOpenRequest request)
    {
        if (!request.IsValid) { viewModel.ShowNotice("文件未打开", request.Error!, NoticeSeverity.Warning); return; }
        if (request.IsActivationOnly) return;
        if (!Gate.CanOpenFile) { ShowOpenInProgress(); return; }
        switch (openGate.Admit(request))
        {
            case OpenRequestAdmission.Start: await OpenReservedAsync(request); break;
            case OpenRequestAdmission.Rejected: ShowOpenInProgress(); break;
        }
    }

    public async Task OpenReservedAsync(FileOpenRequest request)
    {
        using var openLease = Gate.TryEnter(UiInteractionScope.FileOpen);
        try { await OpenConfirmedAsync(request); }
        finally { openGate.Complete(); }
    }

    public async Task OpenConfirmedAsync(FileOpenRequest request)
    {
        if (!await ConfirmDiscardAsync() || Gate.IsClosingApproved) return;
        var checkedRequest = FileOpenRequest.FromPaths([request.Path!], allowTask: request.IsTask);
        if (!checkedRequest.IsValid) { viewModel.ShowNotice("文件未打开", checkedRequest.Error!, NoticeSeverity.Warning); return; }
        viewModel.DismissNoticeCommand.Execute(null);
        if (request.IsTask) await LoadTaskAsync(request.Path!);
        else if (request.Kind == FileOpenKind.Nc) await Session.LoadNcAsync(request.Path!);
        else await Session.LoadCadAsync(request.Path!);
    }

    public async Task<bool> SaveOrExportFileAsync(bool nc, bool forcePicker)
    {
        if (!Gate.CanStartFileWrite || Session.Document is null) return false;
        commitPendingInputs();
        if (nc && !Session.CanExport) return false;
        if (!nc && !Session.CanSaveTask) return false;
        using var writeLease = Gate.TryEnter(UiInteractionScope.FileWrite);
        if (writeLease is null) return false;

        var document = Session.Document;
        var expectedRevision = Session.Revision;
        try
        {
            var directory = nc ? Session.Store.NcDirectory : Session.Store.TaskDirectory;
            if (nc && Session.IsBatchMode)
                return await ExportBatchToDirectoryAsync(document, Session.Revision, directory, forcePicker);

            var path = nc ? SavePaths.NcPath(Session.SourcePath, directory) : SavePaths.TaskPath(Session.SourcePath, directory, Session.TaskPath);
            var existingTask = !nc && !forcePicker && Session.TaskPath is not null &&
                path.Equals(Path.GetFullPath(Session.TaskPath), StringComparison.OrdinalIgnoreCase);
            while (true)
            {
                if (forcePicker)
                {
                    var picked = await dialogs.PickSaveAsync(directory, Path.GetFileName(path), nc ? ".nc" : ".json", nc ? "NC 程序" : "加工任务 (.cad2nc.json)");
                    if (picked is null) return false;
                    path = nc ? SavePaths.NormalizeNcPath(picked) : SavePaths.NormalizeTaskPath(picked);
                    existingTask = false;
                }
                if (File.Exists(path) && !existingTask)
                {
                    var decision = await dialogs.ShowMessageDialogAsync("文件已存在", path, "覆盖", "取消", "另存为…");
                    if (decision == ContentDialogResult.Secondary) { forcePicker = true; continue; }
                    if (decision != ContentDialogResult.Primary) return false;
                }
                if (Gate.IsClosingApproved || !ReferenceEquals(document, Session.Document) || Session.Revision != expectedRevision) return false;
                if (nc) await Session.ExportNcAsync(path);
                else await Session.SaveTaskAsync(path);
                viewModel.ShowNotice(
                    nc ? "NC 已导出" : "任务已保存",
                    FormatFileNoticeMessage(path),
                    NoticeSeverity.Success,
                    "打开文件夹",
                    "dir:" + Path.GetDirectoryName(path)!,
                    toolTip: path);
                return true;
            }
        }
        catch (Exception error)
        {
            viewModel.ShowNotice(nc ? "导出失败" : "保存失败", error.Message, NoticeSeverity.Error, "更换保存位置…", nc ? "retry:nc" : "retry:task");
            return false;
        }
    }

    public async Task BatchExportAsync()
    {
        if (!viewModel.CanBatchExport || Session.Document is null) return;
        commitPendingInputs();
        if (viewModel.ValidationErrors.Count > 0) return;
        using var writeLease = Gate.TryEnter(UiInteractionScope.FileWrite);
        if (writeLease is null) return;

        var document = Session.Document;
        var revision = Session.Revision;
        if (!Session.IsBatchMode || Session.HasStalePlan || Session.BatchResult?.Succeeded != true)
        {
            var batch = await Session.GenerateBatchAsync();
            if (!batch.Succeeded || batch.Programs.IsDefaultOrEmpty)
            {
                var errorMessage = string.Join("；", batch.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Message).Distinct());
                viewModel.ShowNotice("批量导出失败", string.IsNullOrWhiteSpace(errorMessage) ? "未能生成有效的批量 NC 程序。" : errorMessage, NoticeSeverity.Error);
                return;
            }
            revision = Session.Revision;
        }
        await ExportBatchToDirectoryAsync(document, revision, Session.Store.NcDirectory, forcePicker: false);
    }

    public async Task ChooseSettingsDirectoryAsync(bool nc)
    {
        var current = nc ? Session.Store.NcDirectory : Session.Store.TaskDirectory;
        var selected = await dialogs.PickFolderAsync(current);
        if (selected is null || Gate.IsClosingApproved) return;
        viewModel.ClearSettingsError();
        if (nc) viewModel.UpdateNcDirectoryCommand.Execute(selected);
        else viewModel.UpdateTaskDirectoryCommand.Execute(selected);
    }

    public async Task OpenSettingsDirectoryAsync(bool nc)
    {
        using var lease = Gate.TryEnter(UiInteractionScope.SettingsAction);
        if (lease is null) return;
        var current = nc ? Session.Store.NcDirectory : Session.Store.TaskDirectory;
        await dialogs.OpenDirectoryAsync(current);
        viewModel.ClearSettingsError();
    }

    public async Task ImportConfigAsync()
    {
        if (!viewModel.CanManageSettingsParameters) return;
        using var lease = Gate.TryEnter(UiInteractionScope.SettingsAction);
        if (lease is null) return;
        viewModel.ClearSettingsError();
        var path = await dialogs.PickOpenAsync(".json");
        if (path is null || Gate.IsClosingApproved) return;
        var preset = await Task.Run(() => ParameterConfigurationStorage.Read(path));
        if (Gate.IsClosingApproved) return;
        var revision = Session.Revision;
        var result = await dialogs.ShowConfigurationDiffDialogAsync(preset.Name, Session.Config, preset.Config);
        if (result != ContentDialogResult.Primary || Gate.IsClosingApproved) return;
        if (Session.Revision != revision) { viewModel.ShowNotice("参数尚未应用", "当前任务已变化，请重新导入并核对。", NoticeSeverity.Warning); return; }
        viewModel.ApplyImportedPreset(preset);
    }

    public async Task ExportConfigAsync()
    {
        if (!viewModel.CanExportReusableConfig) return;
        commitPendingInputs();
        if (viewModel.HasReusableConfigurationErrors) { viewModel.ShowNotice("参数仍有错误", "修正参数后再导出配置。", NoticeSeverity.Warning); return; }
        using var lease = Gate.TryEnter(UiInteractionScope.SettingsAction);
        if (lease is null) return;
        viewModel.ClearSettingsError();
        var config = Session.Config;
        var name = viewModel.IsConfigurationCustomized ? "自定义加工参数" : viewModel.ConfigurationName;
        var filename = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ParameterConfigurationStorage.Extension;
        while (true)
        {
            var selected = await dialogs.PickSaveAsync(Session.Store.TaskDirectory, filename, ".json", "加工参数配置 (.cad2nc.config.json)");
            if (selected is null || Gate.IsClosingApproved) return;
            var path = ParameterConfigurationStorage.NormalizePath(selected);
            if (path.Equals(Session.TaskPath, StringComparison.OrdinalIgnoreCase) || path.Equals(Session.SourcePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("参数配置不能覆盖当前加工任务或源图纸，请选择其它文件名。");
            if (File.Exists(path))
            {
                var decision = await dialogs.ShowMessageDialogAsync("配置文件已存在", path, "覆盖", "取消", "另存为…");
                if (decision == ContentDialogResult.Secondary) continue;
                if (decision != ContentDialogResult.Primary || Gate.IsClosingApproved) return;
            }
            path = await Task.Run(() => ParameterConfigurationStorage.Save(path, name, config));
            viewModel.ShowNotice(
                "参数配置已导出",
                FormatFileNoticeMessage(path),
                NoticeSeverity.Success,
                "打开文件夹",
                "dir:" + Path.GetDirectoryName(path)!,
                toolTip: path);
            return;
        }
    }

    public async Task<bool> ConfirmDiscardAsync()
    {
        using var confirmLease = Gate.TryEnter(UiInteractionScope.ConfirmingDiscard);
        if (confirmLease is null) return false;
        if (Session.IsBusy)
        {
            var result = await dialogs.ShowMessageDialogAsync("当前任务正在处理", "停止当前导入或计算，再打开另一份文件？", "停止并继续", "返回");
            if (result != ContentDialogResult.Primary) return false;
            Session.Cancel();
            if (Session.IsBusy)
            {
                var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Changed(object? _, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(WorkbenchSession.IsBusy) && !Session.IsBusy) idle.TrySetResult(); }
                Session.PropertyChanged += Changed;
                try { if (Session.IsBusy) await idle.Task; }
                finally { Session.PropertyChanged -= Changed; }
            }
        }
        if (!Session.IsDirty || Session.Document is null) return true;
        var discard = await dialogs.ShowMessageDialogAsync("保存当前加工任务？", "轮廓加工选择和参数有未保存的修改。", "保存", "取消", "不保存", destructiveSecondary: true);
        if (discard == ContentDialogResult.Secondary) return true;
        if (discard != ContentDialogResult.Primary || !await SaveOrExportFileAsync(nc: false, forcePicker: false)) return false;
        if (!Session.IsDirty) return true;
        viewModel.ShowNotice("仍有未保存的修改", "保存期间加工内容又有变化，已保留当前任务。请再次保存后打开新文件。", NoticeSeverity.Warning);
        return false;
    }

    public void ShowOpenInProgress() =>
        viewModel.ShowNotice("暂未打开新文件", "当前打开流程或对话框尚未结束，请完成后再拖入文件。", NoticeSeverity.Info);

    private async Task LoadTaskAsync(string path)
    {
        var expectedTaskPath = Path.GetFullPath(path);
        var previousRevision = Session.Revision;
        try
        {
            await Session.LoadTaskAsync(path);
            if (Session.Revision != previousRevision && string.Equals(Session.TaskPath, expectedTaskPath, StringComparison.OrdinalIgnoreCase))
                viewModel.SetConfigurationSource("任务中的参数", Session.Config);
        }
        catch (SourceFileMissingException error)
        {
            var result = await dialogs.ShowMessageDialogAsync("找不到任务源图纸", $"{error.SourcePath}\n\n请选择原 CAD 文件。内容不一致时不会套用旧轮廓选择。", "定位图纸", "取消");
            if (result != ContentDialogResult.Primary) return;
            var relocated = await dialogs.PickOpenAsync(".dwg", ".dxf");
            if (relocated is null) return;
            var relocatedRevision = Session.Revision;
            await Session.LoadTaskAsync(path, relocated);
            if (Session.Revision != relocatedRevision && string.Equals(Session.TaskPath, expectedTaskPath, StringComparison.OrdinalIgnoreCase))
                viewModel.SetConfigurationSource("任务中的参数", Session.Config);
        }
    }

    private async Task<bool> ExportBatchToDirectoryAsync(CadDocument document, long revision, string directory, bool forcePicker)
    {
        var batch = Session.BatchResult;
        if (batch is null || !Session.CanExport) return false;
        BatchExportManifest manifest;
        while (true)
        {
            if (forcePicker)
            {
                var picked = await dialogs.PickFolderAsync(directory);
                if (picked is null) return false;
                directory = picked;
            }

            manifest = await Task.Run(() => new BatchExportManifest(directory, batch));
            if (Gate.IsClosingApproved) return false;
            var decision = await dialogs.ReviewBatchAsync(manifest);
            if (decision == ContentDialogResult.Secondary) { forcePicker = true; continue; }
            if (decision != ContentDialogResult.Primary) return false;
            break;
        }

        if (Gate.IsClosingApproved || !ReferenceEquals(Session.Document, document) || Session.Revision != revision ||
            !ReferenceEquals(Session.BatchResult, batch) || !Session.CanExport)
        {
            viewModel.ShowNotice("批量导出已取消", "当前图纸或参数已变化，请重新导出。", NoticeSeverity.Warning);
            return false;
        }
        var paths = await Session.ExportReviewedBatchAsync(manifest);
        viewModel.ShowNotice(
            "批量 NC 已导出",
            $"共导出 {paths.Length} 个文件至 {directory}",
            NoticeSeverity.Success,
            "打开文件夹",
            "dir:" + directory,
            toolTip: string.Join(Environment.NewLine, paths));
        return true;
    }

    private static string FormatFileNoticeMessage(string path)
    {
        var fileName = Path.GetFileName(path);
        var directory = Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(directory) ? fileName : $"{fileName} · {directory}";
    }
}
