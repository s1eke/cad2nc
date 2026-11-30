using Cad2Nc.Application.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cad2Nc.App.Views;

public sealed partial class GuidePageView : UserControl
{
    private WorkbenchViewModel? _viewModel;

    public GuidePageView() => InitializeComponent();

    public WorkbenchViewModel? ViewModel => _viewModel;

    public event EventHandler<string>? LocateFieldRequested;

    public void Initialize(WorkbenchViewModel viewModel)
    {
        _viewModel = viewModel;
        Bindings.Update();
    }

    private void Back_Click(object sender, RoutedEventArgs e) =>
        _viewModel?.NavigateCommand.Execute(AppPage.Workbench);

    private void LocateField_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string field && !string.IsNullOrWhiteSpace(field))
            LocateFieldRequested?.Invoke(this, field);
    }
}
