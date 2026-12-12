using System.Collections.Immutable;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cad2Nc.App.Services;

/// <summary>
/// Platform service orchestrating 60×40 mm board label scope selection and Windows print submission.
/// Always applies the current window theme to the print scope ContentDialog.
/// </summary>
internal sealed class WinUiPrintingService(
    Window window,
    WinUiFileDialogService dialogs,
    WorkbenchViewModel viewModel) : IDisposable
{
    private readonly IBoardLabelPrinter _printer = new WindowsBoardLabelPrinter();

    public async Task PrintLabelsAsync()
    {
        if (!viewModel.CanPrintLabels) return;
        using var printLease = viewModel.Gate.TryEnter(UiInteractionScope.Printing);
        if (printLease is null) return;

        var session = viewModel.Session;
        try
        {
            var document = session.Document;
            var revision = session.Revision;
            var all = BuildLabelBatch(DateTimeOffset.UtcNow);
            if (all.IsEmpty)
            {
                viewModel.ShowNotice("暂时无法打印标签", "请先生成一份有效刀路。", NoticeSeverity.Warning);
                return;
            }

            var labels = await ChooseLabelScopeAsync(all);
            if (labels is null || labels.IsEmpty) return;
            if (viewModel.Gate.IsClosingApproved || !ReferenceEquals(session.Document, document) ||
                session.Revision != revision || !session.CanExport)
            {
                viewModel.ShowNotice("打印已取消", "当前图纸或刀路状态已变化，请重新生成后再试。", NoticeSeverity.Warning);
                return;
            }

            viewModel.ShowNotice("正在准备标签", $"即将打印 {labels.Labels.Length} 张 60×40 mm 标签，请在系统打印窗口确认纸张规格。", NoticeSeverity.Info);
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            var result = await _printer.PrintAsync(hwnd, labels.Labels);
            switch (result)
            {
                case BoardLabelPrintResult.Submitted:
                    viewModel.ShowNotice("打印任务已提交", $"已提交 {labels.Labels.Length} 张母板标签。", NoticeSeverity.Success);
                    break;
                case BoardLabelPrintResult.Canceled:
                    viewModel.ShowNotice("打印已取消", "已取消本次标签打印。", NoticeSeverity.Info);
                    break;
                default:
                    viewModel.ShowNotice("无法打印标签", "未能启动系统打印或打印任务失败，请检查打印机状态后重试。", NoticeSeverity.Error);
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            viewModel.ShowNotice("无法打印标签", error.Message, NoticeSeverity.Error);
        }
    }

    private BoardLabelBatch BuildLabelBatch(DateTimeOffset printedAt)
    {
        var session = viewModel.Session;
        if (session.Document is not { } document) return new([]);
        if (session.IsBatchMode && session.BatchResult is { } batch)
            return BoardLabelBuilder.BuildBatch(document, batch, null, printedAt, GetOrderName());
        if (session.Plan is { } plan)
        {
            var ncFile = Path.GetFileName(SavePaths.NcPath(session.SourcePath, session.Store.NcDirectory));
            return BoardLabelBuilder.BuildSingle(document, plan, ncFile, printedAt, GetOrderName());
        }
        return new([]);
    }

    private string GetOrderName()
    {
        var session = viewModel.Session;
        var taskName = session.TaskPath is null ? null : Path.GetFileNameWithoutExtension(session.TaskPath);
        if (taskName?.EndsWith(".cad2nc", StringComparison.OrdinalIgnoreCase) == true)
            taskName = taskName[..^7];
        return string.IsNullOrWhiteSpace(taskName)
            ? Path.GetFileNameWithoutExtension(session.SourcePath)
            : taskName;
    }

    private async Task<BoardLabelBatch?> ChooseLabelScopeAsync(BoardLabelBatch all)
    {
        if (all.Labels.Length == 1) return all;
        using var dialogLease = viewModel.Gate.TryEnter(UiInteractionScope.ModalDialog);
        if (dialogLease is null) return null;

        var currentId = viewModel.Session.SelectedBatchSheetId;
        var allRadio = new RadioButton { Content = $"全部母板（{all.Labels.Length} 张）", IsChecked = true };
        var currentRadio = new RadioButton
        {
            Content = currentId is null ? "当前母板（请先在结果列表中选择）" : $"当前母板（{currentId}）",
            IsEnabled = currentId is not null
        };
        var preview = (await BoardLabelPage.CreateAsync(all.Labels[0])).Root;
        if (viewModel.Gate.IsClosingApproved) return null;
        preview.HorizontalAlignment = HorizontalAlignment.Left;
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = "标签为 60×40 mm 横向热敏格式；二维码只包含离线板卡身份信息。请在系统打印窗口确认打印机纸张已设为 60×40 mm。",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(allRadio);
        content.Children.Add(currentRadio);
        content.Children.Add(new TextBlock
        {
            Text = "预览（第一张）",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 0)
        });
        content.Children.Add(preview);

        // CreateStyledDialog explicitly applies RequestedTheme = root.ActualTheme + Endfield button styles.
        var dialog = dialogs.CreateStyledDialog("选择打印范围", content, "打印", "取消");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        if (currentRadio.IsChecked == true && currentId is not null)
            return new(all.Labels.Where(label => string.Equals(label.BoardId, currentId, StringComparison.Ordinal)).ToImmutableArray());
        return all;
    }

    public void Dispose() => _printer.Dispose();
}
