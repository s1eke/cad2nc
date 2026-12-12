using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;

namespace Cad2Nc.App.Services;

/// <summary>
/// WinUI 3 platform service for file/folder pickers, shell folder launch, and Endfield-themed ContentDialogs,
/// strictly gated through <see cref="UiInteractionGate"/>.
/// </summary>
internal sealed class WinUiFileDialogService(Window window, FrameworkElement root, UiInteractionGate gate)
{
    public async Task<string?> PickOpenAsync(params string[] extensions)
    {
        using var lease = gate.TryEnter(UiInteractionScope.FilePicker);
        if (lease is null) return null;
        var picker = new FileOpenPicker(window.AppWindow.Id) { ViewMode = PickerViewMode.List };
        foreach (var extension in extensions) picker.FileTypeFilter.Add(extension);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public async Task<string?> PickSaveAsync(string directory, string suggestedFileName, string defaultExtension, string filterLabel)
    {
        using var lease = gate.TryEnter(UiInteractionScope.FilePicker);
        if (lease is null) return null;
        var (resolvedDirectory, exists) = await Task.Run(() =>
        {
            var target = directory;
            try { Directory.CreateDirectory(target); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { target = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); }
            return (target, Directory.Exists(target));
        });
        if (gate.IsClosingApproved) return null;
        var picker = new FileSavePicker(window.AppWindow.Id)
        {
            SuggestedFileName = suggestedFileName,
            DefaultFileExtension = defaultExtension,
            ShowOverwritePrompt = false
        };
        if (exists) picker.SuggestedFolder = resolvedDirectory;
        picker.FileTypeChoices.Add(filterLabel, new[] { defaultExtension });
        return (await picker.PickSaveFileAsync())?.Path;
    }

    public async Task<string?> PickFolderAsync(string? currentDirectory = null)
    {
        using var lease = gate.TryEnter(UiInteractionScope.FilePicker);
        if (lease is null) return null;
        var exists = !string.IsNullOrWhiteSpace(currentDirectory) && await Task.Run(() => Directory.Exists(currentDirectory));
        if (gate.IsClosingApproved) return null;
        var picker = new FolderPicker(window.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        if (exists) picker.SuggestedFolder = currentDirectory!;
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    public async Task OpenDirectoryAsync(string directory)
    {
        await Task.Run(() => Directory.CreateDirectory(directory));
        if (!await Launcher.LaunchFolderPathAsync(directory))
            throw new IOException("无法打开文件夹：" + directory);
    }

    public async Task<ContentDialogResult> ShowMessageDialogAsync(
        string title,
        string message,
        string primary,
        string close,
        string? secondary = null,
        bool destructiveSecondary = false)
    {
        using var lease = gate.TryEnter(UiInteractionScope.ModalDialog);
        if (lease is null) return ContentDialogResult.None;
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var body = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        if (resources.TryGetValue("EfBodyStyle", out var bodyStyle) && bodyStyle is Style textStyle)
            body.Style = textStyle;
        var dialog = CreateStyledDialog(title, body, primary, close, secondary, destructiveSecondary, ContentDialogButton.Primary);
        return await dialog.ShowAsync();
    }

    public async Task<ContentDialogResult> ReviewBatchAsync(BatchExportManifest manifest)
    {
        using var lease = gate.TryEnter(UiInteractionScope.ModalDialog);
        if (lease is null) return ContentDialogResult.None;

        var overwrite = manifest.OverwriteCount;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = $"{manifest.Targets.Length} 个 NC 文件  ·  {manifest.Targets.Sum(t => t.RouteCount)} 条刀路  ·  将覆盖 {overwrite} 个文件",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock { Text = manifest.DirectoryPath, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        var items = new ListView { SelectionMode = ListViewSelectionMode.None, MaxHeight = 280 };
        foreach (var item in manifest.Targets)
        {
            items.Items.Add(new TextBlock
            {
                Text = $"母板 {item.SheetId}  ·  {item.RouteCount} 条刀路  ·  {(item.Overwrites ? "覆盖" : "新建")}\n{Path.GetFileName(item.Path)}",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 5)
            });
        }
        content.Children.Add(items);
        var dialog = CreateStyledDialog("核对多板导出清单", content, overwrite > 0 ? "覆盖并导出" : "确认导出",
            "取消", "更换目录", defaultButton: overwrite > 0 ? ContentDialogButton.Close : ContentDialogButton.Primary);
        return await dialog.ShowAsync();
    }

    public async Task<ContentDialogResult> ShowConfigurationDiffDialogAsync(
        string presetName,
        ConversionConfig current,
        ConversionConfig candidate)
    {
        using var lease = gate.TryEnter(UiInteractionScope.ModalDialog);
        if (lease is null) return ContentDialogResult.None;
        var content = BuildConfigurationPreview(
            current,
            candidate,
            "核对下列参数。左边是当前值，右边是导入值。应用后需要重新生成刀路，可使用撤销恢复。",
            root.ActualTheme);
        var dialog = CreateStyledDialog(
            "导入参数配置 │ " + presetName,
            content,
            "应用到当前任务",
            "取消",
            secondary: null,
            destructiveSecondary: false,
            defaultButton: ContentDialogButton.Close);
        return await dialog.ShowAsync();
    }

    public ContentDialog CreateStyledDialog(
        string title,
        object content,
        string primary,
        string close,
        string? secondary = null,
        bool destructiveSecondary = false,
        ContentDialogButton defaultButton = ContentDialogButton.Primary)
    {
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var dialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot,
            RequestedTheme = root.ActualTheme,
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            CloseButtonText = close,
            SecondaryButtonText = secondary ?? "",
            DefaultButton = defaultButton
        };
        if (resources.TryGetValue("EfPrimaryButtonStyle", out var primaryStyleObj) && primaryStyleObj is Style primaryStyle)
            dialog.PrimaryButtonStyle = primaryStyle;
        if (resources.TryGetValue("EfSecondaryButtonStyle", out var secondaryStyleObj) && secondaryStyleObj is Style secondaryStyle)
        {
            dialog.CloseButtonStyle = secondaryStyle;
            dialog.SecondaryButtonStyle = secondaryStyle;
        }
        if (destructiveSecondary && resources.TryGetValue("EfDangerButtonStyle", out var dangerStyleObj) && dangerStyleObj is Style dangerStyle)
            dialog.SecondaryButtonStyle = dangerStyle;
        return dialog;
    }

    private static ScrollViewer BuildConfigurationPreview(ConversionConfig current, ConversionConfig candidate, string introduction, ElementTheme theme)
    {
        var dark = theme == ElementTheme.Dark;
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var ruleBrush = new SolidColorBrush(dark ? ColorHelper.FromArgb(255, 0x35, 0x35, 0x35) : ColorHelper.FromArgb(255, 0xD9, 0xD9, 0xD6));
        var traceBrush = new SolidColorBrush(dark ? ColorHelper.FromArgb(255, 0xFF, 0xFA, 0x00) : ColorHelper.FromArgb(255, 0x16, 0x16, 0x16));
        var paperBrush = new SolidColorBrush(dark ? ColorHelper.FromArgb(255, 0x19, 0x19, 0x19) : ColorHelper.FromArgb(255, 0xF4, 0xF4, 0xF2));
        var signalBrush = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0xFA, 0x00));
        var onSignalBrush = new SolidColorBrush(ColorHelper.FromArgb(255, 0x16, 0x16, 0x16));

        var list = new StackPanel { Spacing = 10, MaxWidth = 620 };
        var introBlock = new TextBlock { Text = introduction, FontSize = 13.5, TextWrapping = TextWrapping.Wrap };
        if (resources.TryGetValue("EfBodyStyle", out var bs) && bs is Style bodyStyle) introBlock.Style = bodyStyle;
        list.Children.Add(introBlock);

        var currentSummary = EffectiveMachiningSummary(current);
        var candidateSummary = EffectiveMachiningSummary(candidate);
        var summaryChanged = currentSummary != candidateSummary;
        var summaryStack = new StackPanel { Spacing = 4 };
        summaryStack.Children.Add(new TextBlock { Text = "有效加工策略", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
        summaryStack.Children.Add(new TextBlock
        {
            Text = $"当前：{currentSummary}\n导入：{candidateSummary}",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = summaryChanged ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
        });
        list.Children.Add(new Border
        {
            Child = summaryStack,
            Background = paperBrush,
            BorderBrush = traceBrush,
            BorderThickness = new Thickness(3, 1, 1, 1),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(12, 8, 12, 8)
        });

        var rowsStack = new StackPanel { Spacing = 0 };
        foreach (var row in ParameterConfigurationStorage.Compare(current, candidate))
        {
            var rowContent = new StackPanel { Spacing = 3 };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            header.Children.Add(new TextBlock
            {
                Text = row.Label,
                FontSize = 12.5,
                FontWeight = row.IsChanged ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (row.IsChanged)
            {
                header.Children.Add(new Border
                {
                    Background = signalBrush,
                    CornerRadius = new CornerRadius(0),
                    Padding = new Thickness(5, 1, 5, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "已变更",
                        FontSize = 10.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                        Foreground = onSignalBrush
                    }
                });
            }
            rowContent.Children.Add(header);
            var valueText = new TextBlock
            {
                Text = $"{row.CurrentValue}  →  {row.ImportedValue}",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = row.IsChanged ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
            };
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);
            rowContent.Children.Add(valueText);
            rowsStack.Children.Add(new Border
            {
                Child = rowContent,
                BorderBrush = ruleBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(0, 8, 0, 8)
            });
        }
        list.Children.Add(rowsStack);
        return new ScrollViewer
        {
            Content = list,
            MaxHeight = 480,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }

    private static string EffectiveMachiningSummary(ConversionConfig config)
    {
        var valid = config.GetValidationErrors().Count == 0;
        var passes = valid ? NcGenerator.DepthPasses(config).Count : 0;
        return valid
            ? passes > 1
                ? config.Machining.LeaveSkin > 0 ? $"留皮 {config.Machining.LeaveSkin:0.###} mm │ {passes} 遍" : $"分层 {passes} 遍"
                : "单次最终深度"
            : "加工遍数待修正";
    }
}
