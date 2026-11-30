using System.ComponentModel;
using Cad2Nc.Application.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cad2Nc.App.Views;

public sealed partial class SettingsPageView : UserControl
{
    private WorkbenchViewModel? _viewModel;

    public SettingsPageView() => InitializeComponent();

    public WorkbenchViewModel? ViewModel => _viewModel;

    public string VersionHeading => $"CAD2NC {typeof(App).Assembly.GetName().Version?.ToString(3) ?? ""} │ WinUI 3";

    public event EventHandler<bool>? ChooseDirectoryRequested;
    public event EventHandler<bool>? OpenDirectoryRequested;
    public event EventHandler? ImportConfigRequested;
    public event EventHandler? ExportConfigRequested;
    public event EventHandler? SaveStartupRequested;
    public event EventHandler? ResetDefaultsRequested;

    public void Initialize(WorkbenchViewModel viewModel)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel = viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Bindings.Update();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkbenchViewModel.SettingsErrorText) && _viewModel?.HasSettingsError == true)
            SettingsError.StartBringIntoView();
    }

    private void Back_Click(object sender, RoutedEventArgs e) =>
        _viewModel?.NavigateCommand.Execute(AppPage.Workbench);

    private void ChooseTaskDir_Click(object sender, RoutedEventArgs e) => ChooseDirectoryRequested?.Invoke(this, false);
    private void ChooseNcDir_Click(object sender, RoutedEventArgs e) => ChooseDirectoryRequested?.Invoke(this, true);
    private void OpenTaskDir_Click(object sender, RoutedEventArgs e) => OpenDirectoryRequested?.Invoke(this, false);
    private void OpenNcDir_Click(object sender, RoutedEventArgs e) => OpenDirectoryRequested?.Invoke(this, true);

    private void ResetTaskDir_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.ClearSettingsError();
        _viewModel?.UpdateTaskDirectoryCommand.Execute(null);
    }

    private void ResetNcDir_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.ClearSettingsError();
        _viewModel?.UpdateNcDirectoryCommand.Execute(null);
    }

    private void ImportConfig_Click(object sender, RoutedEventArgs e) => ImportConfigRequested?.Invoke(this, EventArgs.Empty);
    private void ExportConfig_Click(object sender, RoutedEventArgs e) => ExportConfigRequested?.Invoke(this, EventArgs.Empty);
    private void SaveStartup_Click(object sender, RoutedEventArgs e) => SaveStartupRequested?.Invoke(this, EventArgs.Empty);
    private void ResetDefaults_Click(object sender, RoutedEventArgs e) => ResetDefaultsRequested?.Invoke(this, EventArgs.Empty);
}
