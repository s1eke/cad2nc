using Cad2Nc.App.Controls;
using Cad2Nc.Application;
using Cad2Nc.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;

namespace Cad2Nc.App;

public sealed partial class MainWindow
{
    private bool _settingsInitialized, _syncingSettings, _settingsActionPending;
    private ComboBox? _settingsTheme, _settingsWorkMode;
    private TextBlock? _settingsTaskDirectory, _settingsNcDirectory, _settingsError, _settingsParameterHint, _settingsStartupSummary;
    private readonly List<Control> _settingsPreferenceControls = [];
    private readonly Dictionary<string, Button> _settingsParameterButtons = [];

    private bool SettingsActionBlocked => ConfigurationActionBlocked || _closingApproved;

    private void RefreshSettings()
    {
        if (!_settingsInitialized) InitializeSettings();
        _syncingSettings = true;
        try
        {
            _settingsTheme!.SelectedIndex = _session.Store.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
            _settingsWorkMode!.SelectedIndex = _session.Store.AdvancedMode ? 1 : 0;
            _settingsTaskDirectory!.Text = _session.Store.TaskDirectory;
            _settingsNcDirectory!.Text = _session.Store.NcDirectory;
            foreach (var control in _settingsPreferenceControls) control.IsEnabled = !SettingsActionBlocked;
            var parametersEnabled = !SettingsActionBlocked && !_session.IsNcDocument;
            foreach (var (action, button) in _settingsParameterButtons)
                button.IsEnabled = parametersEnabled && (action is not ("export" or "startup") || !HasReusableConfigurationErrors);
            var startup = _session.Store.StartupConfig;
            _settingsStartupSummary!.Text = $"启动默认 │ {ConfigurationDefaults.Name(startup.Machine.Profile)}\n板厚 {startup.Machining.BoardThickness:0.###} mm │ {(startup.Machining.ZReference == ZReference.WorkpieceBottom ? "板底 Z0" : "板面 Z0")} │ 安全 Z{startup.Machining.SafeZ:0.###}\n{LeaveSkinLabel(startup)}";
            _settingsParameterHint!.Text = _session.IsNcDocument
                ? "当前为只读 NC。打开 CAD 后可管理加工参数和启动默认值。"
                : _session.IsBusy ? "处理完成后可管理参数配置。"
                : HasReusableConfigurationErrors ? "当前工艺参数有错误，修正后可导出或保存为启动默认；也可导入或恢复机床内置值。"
                : "导入、恢复或切换机床后需重新生成刀路，可撤销。启动默认不包含本图母板与手动原点，不改变其他任务。";
        }
        finally { _syncingSettings = false; }
    }

    private void InitializeSettings()
    {
        _settingsInitialized = true;
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var heading = new StackPanel { Spacing = 6 };
        var eyebrow = new TextBlock { Text = "// CONFIGURATION" };
        if (resources.TryGetValue("EfEyebrowStyle", out var eyebrowStyleObj) && eyebrowStyleObj is Style eyebrowStyle)
            eyebrow.Style = eyebrowStyle;
        heading.Children.Add(eyebrow);

        var title = new TextBlock { Text = "设置" };
        if (resources.TryGetValue("EfPageTitleStyle", out var pageTitleStyleObj) && pageTitleStyleObj is Style pageTitleStyle)
            title.Style = pageTitleStyle;
        else
        {
            title.FontSize = 26;
            title.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        }
        heading.Children.Add(title);
        heading.Children.Add(new TriColorStrip { Height = 3, Margin = new Thickness(0, 2, 0, 4) });
        heading.Children.Add(SettingsNote("管理应用外观、保存位置与可复用的加工参数。"));
        SettingsContent.Children.Add(heading);
        _settingsError = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Style = (Style)resources["InspectionError"]
        };
        AutomationProperties.SetAutomationId(_settingsError, "SettingsError");
        AutomationProperties.SetLiveSetting(_settingsError, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        SettingsContent.Children.Add(_settingsError);

        var appearance = AddSettingsCard("01", "APPEARANCE", "外观");
        _settingsTheme = new ComboBox
        {
            Header = "应用主题", ItemsSource = new[] { "跟随系统", "浅色", "深色" },
            MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(_settingsTheme, "SettingsTheme");
        AutomationProperties.SetName(_settingsTheme, "应用主题");
        _settingsTheme.SelectionChanged += SettingsTheme_Changed;
        _settingsPreferenceControls.Add(_settingsTheme);
        appearance.Children.Add(_settingsTheme);

        _settingsWorkMode = new ComboBox
        {
            Header = "工作模式",
            ItemsSource = new[] { "简单模式（默认）", "高级模式" },
            MinHeight = 36,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(_settingsWorkMode, "SettingsWorkMode");
        AutomationProperties.SetName(_settingsWorkMode, "工作模式");
        _settingsWorkMode.SelectionChanged += SettingsWorkMode_Changed;
        _settingsPreferenceControls.Add(_settingsWorkMode);
        appearance.Children.Add(_settingsWorkMode);

        var files = AddSettingsCard("02", "STORAGE", "文件保存");
        AddSettingsDirectory(files, "默认任务文件夹", false);
        AddSettingsDirectory(files, "默认 NC 文件夹", true);
        files.Children.Add(SettingsNote("目录更改立即保存，已有文件保留在原位置。"));

        var parameters = AddSettingsCard("03", "PARAMETERS", "参数配置");
        _settingsStartupSummary = SettingsNote("");
        parameters.Children.Add(_settingsStartupSummary);
        _settingsParameterHint = SettingsNote("");
        parameters.Children.Add(_settingsParameterHint);
        var parameterActions = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        parameterActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        parameterActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        parameterActions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        parameterActions.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var (label, action, id) in new[]
        {
            ("导入参数", "import", "SettingsImport"),
            ("导出当前参数", "export", "SettingsExport"),
            ("保存当前参数为启动默认", "startup", "SettingsSaveStartup"),
            ("恢复所选机床内置值", "reset", "SettingsReset")
        })
        {
            var button = new Button
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 38
            };
            if (resources.TryGetValue("EfSecondaryButtonStyle", out var secondaryStyleObj) && secondaryStyleObj is Style secondaryStyle)
                button.Style = secondaryStyle;
            AutomationProperties.SetAutomationId(button, id);
            AutomationProperties.SetName(button, label);
            button.Click += async (_, _) =>
            {
                try { await RunSettingsParameterActionAsync(action); }
                catch (OperationCanceledException) { }
                catch (Exception error) { ReportSettingsError(error.Message); }
            };
            Grid.SetColumn(button, _settingsParameterButtons.Count % 2);
            Grid.SetRow(button, _settingsParameterButtons.Count / 2);
            parameterActions.Children.Add(button);
            _settingsParameterButtons.Add(action, button);
        }
        parameters.Children.Add(parameterActions);

        var about = AddSettingsCard("04", "ABOUT", "关于 CAD2NC");
        var version = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "";
        var versionText = new TextBlock { Text = $"CAD2NC {version} │ WinUI 3" };
        if (resources.TryGetValue("EfFieldDataStyle", out var fieldStyleObj) && fieldStyleObj is Style fieldStyle)
            versionText.Style = fieldStyle;
        else
            versionText.FontSize = 14;
        about.Children.Add(versionText);
        about.Children.Add(SettingsNote("二维 CAD 轮廓与预补偿 NC 加工工作台"));
        about.Children.Add(SettingsNote("GPLv3 │ ACadSharp / NetTopologySuite │ 第三方许可随发布包提供。"));
    }

    private StackPanel AddSettingsCard(string index, string eyebrow, string title)
    {
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var content = new StackPanel { Spacing = 14 };
        var headerGrid = new Grid { ColumnSpacing = 10 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var indexText = new TextBlock
        {
            Text = index,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xED, 0xED, 0xED))
        };
        if (resources.TryGetValue("EfFontDisplay", out var displayFont) && displayFont is FontFamily df)
            indexText.FontFamily = df;
        headerGrid.Children.Add(new Border
        {
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 0x16, 0x16, 0x16)),
            BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(255, 0x3A, 0x3A, 0x3A)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = indexText
        });

        var titleText = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
        if (resources.TryGetValue("EfSectionHeadingStyle", out var sectionStyleObj) && sectionStyleObj is Style sectionStyle)
            titleText.Style = sectionStyle;
        else
        {
            titleText.FontSize = 16;
            titleText.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        }
        Grid.SetColumn(titleText, 1);
        headerGrid.Children.Add(titleText);

        var eyebrowText = new TextBlock { Text = "// " + eyebrow, VerticalAlignment = VerticalAlignment.Center };
        if (resources.TryGetValue("EfEyebrowStyle", out var eyebrowStyleObj) && eyebrowStyleObj is Style eyebrowStyle)
            eyebrowText.Style = eyebrowStyle;
        Grid.SetColumn(eyebrowText, 2);
        headerGrid.Children.Add(eyebrowText);

        content.Children.Add(headerGrid);

        var card = new Border
        {
            Child = content,
            CornerRadius = new CornerRadius(0),
            Style = resources.TryGetValue("EfSettingsCardStyle", out var settingsStyleObj) && settingsStyleObj is Style settingsStyle
                ? settingsStyle
                : (Style)resources["InspectionCard"]
        };
        SettingsContent.Children.Add(card);
        return content;
    }

    private static TextBlock SettingsNote(string text) => new()
    {
        Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap,
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["InspectionNeutral"]
    };

    private void AddSettingsDirectory(StackPanel card, string label, bool nc)
    {
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var group = new StackPanel { Spacing = 8 };
        var labelText = new TextBlock { Text = label };
        if (resources.TryGetValue("EfUiLabelStyle", out var labelStyleObj) && labelStyleObj is Style labelStyle)
            labelText.Style = labelStyle;
        else
            labelText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        group.Children.Add(labelText);
        var path = SettingsNote("");
        path.IsTextSelectionEnabled = true;
        AutomationProperties.SetAutomationId(path, nc ? "SettingsNcDirectory" : "SettingsTaskDirectory");
        if (nc) _settingsNcDirectory = path; else _settingsTaskDirectory = path;
        group.Children.Add(path);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Add("更改…", "更改" + label, async () => await ChooseSettingsDirectoryAsync(nc));
        Add("打开", "打开" + label, async () => await OpenSettingsDirectoryAsync(nc));
        Add("恢复默认", "恢复" + label, () => { ResetSettingsDirectory(nc); return Task.CompletedTask; });
        group.Children.Add(actions);
        card.Children.Add(group);

        void Add(string text, string name, Func<Task> action)
        {
            var button = new Button { Content = text, MinHeight = 36 };
            if (resources.TryGetValue("EfSecondaryButtonStyle", out var secondaryStyleObj) && secondaryStyleObj is Style secondaryStyle)
                button.Style = secondaryStyle;
            AutomationProperties.SetName(button, name);
            button.Click += async (_, _) =>
            {
                try { await action(); }
                catch (OperationCanceledException) { }
                catch (Exception error) { ReportSettingsError(error.Message); }
            };
            actions.Children.Add(button);
            _settingsPreferenceControls.Add(button);
        }
    }

    private async Task ChooseSettingsDirectoryAsync(bool nc)
    {
        if (SettingsActionBlocked) return;
        _pickerOpen = true;
        RefreshSettings(); QueueRefresh();
        try
        {
            var current = nc ? _session.Store.NcDirectory : _session.Store.TaskDirectory;
            var exists = await Task.Run(() => Directory.Exists(current));
            if (_closingApproved) return;
            var picker = new FolderPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            if (exists) picker.SuggestedFolder = current;
            var selected = await picker.PickSingleFolderAsync();
            if (selected is null || _closingApproved) return;
            if (nc) _session.Store.UpdateNcDirectory(selected.Path); else _session.Store.UpdateTaskDirectory(selected.Path);
            ClearSettingsError();
        }
        catch (Exception error) { ReportSettingsError(error.Message); }
        finally { _pickerOpen = false; RefreshSettings(); QueueRefresh(); }
    }

    private async Task OpenSettingsDirectoryAsync(bool nc)
    {
        if (SettingsActionBlocked) return;
        _settingsActionPending = true;
        RefreshSettings();
        try
        {
            var current = nc ? _session.Store.NcDirectory : _session.Store.TaskDirectory;
            await Task.Run(() => Directory.CreateDirectory(current));
            if (_closingApproved) return;
            if (!await Launcher.LaunchFolderPathAsync(current)) throw new IOException("无法打开文件夹：" + current);
            ClearSettingsError();
        }
        catch (Exception error) { ReportSettingsError(error.Message); }
        finally { _settingsActionPending = false; RefreshSettings(); }
    }

    private void ResetSettingsDirectory(bool nc)
    {
        if (SettingsActionBlocked) return;
        try
        {
            if (nc) _session.Store.UpdateNcDirectory(null); else _session.Store.UpdateTaskDirectory(null);
            ClearSettingsError();
        }
        catch (Exception error) { ReportSettingsError(error.Message); }
        finally { RefreshSettings(); QueueRefresh(); }
    }

    private void SettingsTheme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettings || _settingsTheme is null) return;
        if (SettingsActionBlocked) { RefreshSettings(); return; }
        var previous = _session.Store.Theme;
        var selected = _settingsTheme.SelectedIndex switch { 1 => "Light", 2 => "Dark", _ => "Default" };
        if (selected == previous) return;
        try
        {
            _session.Store.Theme = selected;
            _session.Store.Save();
            _session.CurrentView = _session.CurrentView with { Theme = selected };
            ClearSettingsError();
        }
        catch (Exception error)
        {
            _session.Store.Theme = previous;
            ReportSettingsError(error.Message);
        }
        finally { RefreshSettings(); QueueRefresh(); }
    }

    private void SettingsWorkMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSettings || _settingsWorkMode is null) return;
        if (SettingsActionBlocked) { RefreshSettings(); return; }
        var previous = _session.Store.AdvancedMode;
        var selected = _settingsWorkMode.SelectedIndex == 1;
        if (selected == previous) return;
        try
        {
            _session.Store.AdvancedMode = selected;
            _session.Store.Save();
            _narrowPanel = null;
            _shownConfig = null;
            ClearSettingsError();
        }
        catch (Exception error)
        {
            _session.Store.AdvancedMode = previous;
            ReportSettingsError(error.Message);
        }
        finally { RefreshSettings(); QueueRefresh(); }
    }

    private async Task RunSettingsParameterActionAsync(string action)
    {
        if (SettingsActionBlocked || _session.IsNcDocument) return;
        if (action is "export" or "startup") CommitPendingParameterInputs();
        _settingsActionPending = true;
        ClearSettingsError(); RefreshSettings();
        try
        {
            if (action == "import") await ImportConfigAsync(fromSettingsAction: true);
            else if (action == "export") await ExportConfigAsync(fromSettingsAction: true);
            else if (action == "startup")
            {
                if (HasReusableConfigurationErrors) throw new InvalidOperationException("请先修正工艺参数，再保存启动默认值。");
                _session.Store.SaveStartupConfig(_session.Config);
                ShowNotice("启动默认参数已保存", "下次启动使用当前工艺参数；已打开及已保存的其他任务保持各自参数。", InfoBarSeverity.Success);
            }
            else if (action == "reset")
            {
                var profile = _session.Config.Machine.Profile;
                ApplyNamedConfiguration(new ParameterPreset(ConfigurationDefaults.Name(profile), ConfigurationDefaults.ForProfile(profile)));
                ShowNotice("已恢复所选机床内置值", "可使用撤销恢复之前的参数；需重新生成刀路。启动默认值保持原设置。", InfoBarSeverity.Success);
            }
        }
        catch (Exception error) { ReportSettingsError(error.Message); }
        finally { _settingsActionPending = false; RefreshSettings(); QueueRefresh(); }
    }

    private void ReportSettingsError(string message)
    {
        if (!_settingsInitialized) InitializeSettings();
        _settingsError!.Text = message;
        _settingsError.Visibility = Visibility.Visible;
        _settingsError.StartBringIntoView();
    }

    private void ClearSettingsError()
    {
        if (_settingsError is null) return;
        _settingsError.Text = "";
        _settingsError.Visibility = Visibility.Collapsed;
    }
}
