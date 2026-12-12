using System.ComponentModel;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Cad2Nc.App.Views;

public sealed partial class TitleBarView : UserControl
{
    private static readonly SolidColorBrush SimplePillBorderBrush = new(ColorHelper.FromArgb(255, 0x3A, 0x3A, 0x3A));
    private static readonly SolidColorBrush SimplePillFgBrush = new(ColorHelper.FromArgb(255, 0xC8, 0xC8, 0xC8));
    private static readonly SolidColorBrush AdvancedPillAccentBrush = new(ColorHelper.FromArgb(255, 0xFF, 0xFA, 0x00));

    private WorkbenchViewModel? _viewModel;
    private double _lastWidth;

    public TitleBarView()
    {
        InitializeComponent();
        ShellHeader.SizeChanged += (_, _) => RegionsInvalidated?.Invoke(this, EventArgs.Empty);
        HeaderToolbar.SizeChanged += (_, _) => RegionsInvalidated?.Invoke(this, EventArgs.Empty);
        MainCommands.SizeChanged += (_, _) => RegionsInvalidated?.Invoke(this, EventArgs.Empty);
        MainCommands.DynamicOverflowItemsChanging += (_, _) => RegionsInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public WorkbenchViewModel? ViewModel => _viewModel;

    public Grid ShellHeaderElement => ShellHeader;
    public Grid TitleBarElement => TitleBar;
    public Grid HeaderToolbarElement => HeaderToolbar;
    public CommandBar MainCommandsElement => MainCommands;

    public event EventHandler? OpenCadRequested;
    public event EventHandler? OpenTaskRequested;
    public event EventHandler<string>? OpenRecentRequested;
    public event EventHandler? SaveRequested;
    public event EventHandler? SaveAsRequested;
    public event EventHandler? GenerateRequested;
    public event EventHandler? ExportRequested;
    public event EventHandler? ExportAsRequested;
    public event EventHandler? BatchExportRequested;
    public event EventHandler? PrintLabelRequested;
    public event EventHandler<WorkbenchResultRoute?>? ShowResultsRequested;
    public event EventHandler? RegionsInvalidated;

    public void Initialize(WorkbenchViewModel viewModel)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel = viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Bindings.Update();
        SyncDynamicChrome();
    }

    public void UpdateResponsiveLayout(double windowWidth)
    {
        _lastWidth = windowWidth;
        if (_viewModel is null) return;
        var workbench = _viewModel.IsWorkbenchPage;
        var showContext = workbench && (_viewModel.HasDocument || _viewModel.IsNcDocument || _viewModel.IsAdvancedMode);

        BrandName.Visibility = windowWidth is > 0 and < 580 ? Visibility.Collapsed : Visibility.Visible;
        SimpleModeIndicator.Visibility = windowWidth is > 0 and < 680 ? Visibility.Collapsed : Visibility.Visible;
        DocumentTitle.Visibility = windowWidth is > 0 and < 900 ? Visibility.Collapsed : Visibility.Visible;
        WorkbenchContextBar.Visibility = showContext ? Visibility.Visible : Visibility.Collapsed;
        SelectionHeader.Visibility = showContext ? Visibility.Visible : Visibility.Collapsed;
        ResultContextHeader.Visibility = showContext ? Visibility.Visible : Visibility.Collapsed;
        OpenResultsButton.Visibility = showContext && windowWidth >= 710 && (_viewModel.HasDocument || _viewModel.IsNcDocument) ? Visibility.Visible : Visibility.Collapsed;
        NextActionText.Visibility = showContext && windowWidth >= 1400 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null) return;
        if (e.PropertyName is nameof(WorkbenchViewModel.ActivePage)
            or nameof(WorkbenchViewModel.IsAdvancedMode)
            or nameof(WorkbenchViewModel.IsNcDocument)
            or nameof(WorkbenchViewModel.HasDocument)
            or nameof(WorkbenchViewModel.IsBusy)
            or nameof(WorkbenchViewModel.UiState)
            or nameof(WorkbenchViewModel.CanExport)
            or nameof(WorkbenchViewModel.AreParametersEnabled))
        {
            SyncDynamicChrome();
        }
    }

    private void SyncDynamicChrome()
    {
        if (_viewModel is null) return;
        var vm = _viewModel;
        var workbench = vm.IsWorkbenchPage;
        var editingVis = workbench && !vm.IsNcDocument ? Visibility.Visible : Visibility.Collapsed;
        var advancedEditingVis = workbench && !vm.IsNcDocument && vm.IsAdvancedMode ? Visibility.Visible : Visibility.Collapsed;

        SaveButton.Visibility = SaveAsButton.Visibility = ExportAsButton.Visibility =
            BatchExportButton.Visibility = UndoButton.Visibility = RedoButton.Visibility = editingVis;
        MainCommandsSeparator.Visibility = GenerateButton.Visibility = ExportButton.Visibility =
            PrintLabelButton.Visibility = advancedEditingVis;
        CancelButton.Visibility = workbench && vm.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        GenerateButton.IsEnabled = vm.GenerateCommand.CanExecute(null);
        OpenResultsButton.Visibility = vm.HasDocument || vm.IsNcDocument ? Visibility.Visible : Visibility.Collapsed;

        // Primary CTA style switches between Generate and Export according to WorkbenchUiState.
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        var primary = vm.UiState.PrimaryCommand;
        GenerateButton.Style = (Style)resources[primary == WorkbenchPrimaryCommand.Generate
            ? "PrimaryCommandBarButtonStyle" : "SecondaryCommandBarButtonStyle"];
        ExportButton.Style = (Style)resources[primary == WorkbenchPrimaryCommand.Export
            ? "PrimaryCommandBarButtonStyle" : "SecondaryCommandBarButtonStyle"];

        // Mode indicator pill accent
        SimpleModeIndicator.BorderBrush = vm.IsAdvancedMode ? AdvancedPillAccentBrush : SimplePillBorderBrush;
        SimpleModeIndicatorText.Foreground = vm.IsAdvancedMode ? AdvancedPillAccentBrush : SimplePillFgBrush;

        UpdateResponsiveLayout(_lastWidth);
        RegionsInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void OpenCad_Click(object sender, RoutedEventArgs e) => OpenCadRequested?.Invoke(this, EventArgs.Empty);
    private void OpenTask_Click(object sender, RoutedEventArgs e) => OpenTaskRequested?.Invoke(this, EventArgs.Empty);
    private void Save_Click(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, EventArgs.Empty);
    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveAsRequested?.Invoke(this, EventArgs.Empty);
    private void Generate_Click(object sender, RoutedEventArgs e) => GenerateRequested?.Invoke(this, EventArgs.Empty);
    private void Export_Click(object sender, RoutedEventArgs e) => ExportRequested?.Invoke(this, EventArgs.Empty);
    private void ExportAs_Click(object sender, RoutedEventArgs e) => ExportAsRequested?.Invoke(this, EventArgs.Empty);
    private void BatchExport_Click(object sender, RoutedEventArgs e) => BatchExportRequested?.Invoke(this, EventArgs.Empty);
    private void PrintLabel_Click(object sender, RoutedEventArgs e) => PrintLabelRequested?.Invoke(this, EventArgs.Empty);
    private void GuideMenu_Click(object sender, RoutedEventArgs e) => _viewModel?.NavigateCommand.Execute(AppPage.Guide);
    private void SettingsMenu_Click(object sender, RoutedEventArgs e) => _viewModel?.NavigateCommand.Execute(AppPage.Settings);

    private void DiagnosticBadge_Click(object sender, RoutedEventArgs e) =>
        ShowResultsRequested?.Invoke(this, WorkbenchResultRoute.Diagnostics);

    private void OpenResults_Click(object sender, RoutedEventArgs e) =>
        ShowResultsRequested?.Invoke(this, _viewModel?.IsNcDocument == true ? null : WorkbenchResultRoute.Summary);

    private void RecentMenu_Opening(object sender, object e)
    {
        if (_viewModel is null) return;
        try
        {
            RecentMenu.Items.Clear();
            foreach (var path in _viewModel.Store.RecentTasks)
            {
                var item = new MenuFlyoutItem { Text = Path.GetFileName(path), Tag = path };
                ToolTipService.SetToolTip(item, path);
                item.Click += (_, _) => OpenRecentRequested?.Invoke(this, path);
                RecentMenu.Items.Add(item);
            }
            if (RecentMenu.Items.Count == 0)
                RecentMenu.Items.Add(new MenuFlyoutItem { Text = "暂无最近任务", IsEnabled = false });
        }
        catch (Exception error)
        {
            _viewModel.ShowNotice("无法加载最近任务", error.Message, NoticeSeverity.Error);
        }
    }
}
