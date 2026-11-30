using System.Collections.Specialized;
using System.ComponentModel;
using Cad2Nc.App.Services;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Cad2Nc.App.Views;

public sealed partial class SimpleDockView : UserControl
{
    private static readonly SolidColorBrush AlertDangerLightBrush = new(ColorHelper.FromArgb(255, 0xB3, 0x26, 0x1E));
    private static readonly SolidColorBrush AlertDangerDarkBrush = new(ColorHelper.FromArgb(255, 0xFF, 0x8A, 0x7A));

    private readonly NumberBox[] _coreBoxes;
    private WorkbenchViewModel? _viewModel;
    private bool _syncing = true;
    private bool _syncingSelection;

    public SimpleDockView()
    {
        InitializeComponent();
        SimpleStepDownBox.NumberFormatter = ParameterNumberBoxHelper.CreateTenthsFormatter();
        _coreBoxes = [SimpleBoardThicknessBox, SimpleCuttingDepthBox, SimpleStepDownBox, SimpleDiameterBox];
        ActualThemeChanged += (_, _) => UpdateAlertAccent();
    }

    public WorkbenchViewModel? ViewModel => _viewModel;

    public event EventHandler? OpenCadRequested;
    public event EventHandler? GenerateRequested;
    public event EventHandler? PrintLabelRequested;
    public event EventHandler? HeroActionRequested;
    public event EventHandler? LocateSelectionRequested;

    public void Initialize(WorkbenchViewModel viewModel)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel.SelectedContourIds.CollectionChanged -= SelectedContourIds_Changed;
            _viewModel.ContourFilterApplied -= ContourFilterApplied_Handler;
        }
        _viewModel = viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.SelectedContourIds.CollectionChanged += SelectedContourIds_Changed;
        _viewModel.ContourFilterApplied += ContourFilterApplied_Handler;
        Bindings.Update();
        SyncEditorsFromViewModel();
        SyncListSelectionFromViewModel();
        UpdateDynamicLayout();
    }

    public void CommitPendingInputs(DependencyObject? clickedOutsideSource = null)
    {
        if (_viewModel is null || _syncing || !_viewModel.AreParametersEnabled) return;
        foreach (var box in _coreBoxes)
        {
            if (box.FocusState == FocusState.Unfocused) continue;
            if (clickedOutsideSource is not null && IsDescendantOf(clickedOutsideSource, box)) continue;
            ParameterNumberBoxHelper.CommitFromText(box, _viewModel, ref _syncing);
        }
    }

    public bool FocusField(string field)
    {
        Control? target = field switch
        {
            "BoardThickness" => SimpleBoardThicknessBox,
            "CuttingDepth" => SimpleCuttingDepthBox,
            "LeaveSkin" => SimpleStepDownBox,
            "Diameter" => SimpleDiameterBox,
            "Profile" => SimpleMachineProfileBox,
            "Contours" => SimpleContourList,
            _ => null
        };
        if (target is null) return false;
        DispatcherQueue.TryEnqueue(() =>
        {
            target.StartBringIntoView();
            target.Focus(FocusState.Programmatic);
        });
        return true;
    }

    public void ScrollContourIntoView(ContourRow row)
    {
        if (_viewModel?.IsSimpleContoursExpanded == true)
            SimpleContourList.ScrollIntoView(row);
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null) return;
        if (e.PropertyName is nameof(WorkbenchViewModel.Config)
            or nameof(WorkbenchViewModel.ValidationErrors)
            or nameof(WorkbenchViewModel.AreParametersEnabled))
        {
            SyncEditorsFromViewModel();
        }
        if (e.PropertyName is nameof(WorkbenchViewModel.SimpleAlert)
            or nameof(WorkbenchViewModel.ShowSimpleRegenerate))
        {
            UpdateDynamicLayout();
        }
    }

    private void UpdateDynamicLayout()
    {
        if (_viewModel is null) return;
        SimpleRegenColumn.Width = _viewModel.ShowSimpleRegenerate
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
        UpdateAlertAccent();
    }

    private void UpdateAlertAccent()
    {
        if (_viewModel is null) return;
        var isError = _viewModel.SimpleAlert.Severity == NoticeSeverity.Error;
        if (isError)
            SimpleAlertAccentBar.Background = ActualTheme == ElementTheme.Dark ? AlertDangerDarkBrush : AlertDangerLightBrush;
        else
            SimpleAlertAccentBar.ClearValue(Border.BackgroundProperty);
    }

    private void SyncEditorsFromViewModel()
    {
        if (_viewModel is null) return;
        _syncing = true;
        try
        {
            foreach (var box in _coreBoxes)
                ParameterNumberBoxHelper.SyncFromViewModel(box, _viewModel, ref _syncing);
        }
        finally { _syncing = false; }
    }

    private void SelectedContourIds_Changed(object? sender, NotifyCollectionChangedEventArgs e) =>
        SyncListSelectionFromViewModel();

    private void ContourFilterApplied_Handler(object? sender, EventArgs e) =>
        SyncListSelectionFromViewModel();

    private void SyncListSelectionFromViewModel()
    {
        if (_viewModel is null || _syncingSelection || _viewModel.IsFilteringContours) return;
        _syncingSelection = true;
        try
        {
            var desired = _viewModel.SelectedContourIds.ToHashSet(StringComparer.Ordinal);
            var current = SimpleContourList.SelectedItems.OfType<ContourRow>().Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            if (desired.SetEquals(current)) return;
            SimpleContourList.SelectedItems.Clear();
            foreach (var row in _viewModel.FilteredContours)
            {
                if (desired.Contains(row.Id))
                    SimpleContourList.SelectedItems.Add(row);
            }
        }
        finally { _syncingSelection = false; }
    }

    private void SimpleContourList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null || _syncingSelection || _viewModel.IsFilteringContours) return;
        _syncingSelection = true;
        try
        {
            var ids = SimpleContourList.SelectedItems.OfType<ContourRow>().Select(r => r.Id).ToArray();
            _viewModel.SetSelectedContours(ids);
        }
        finally { _syncingSelection = false; }
    }

    private void Parameter_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_viewModel is null || _syncing) return;
        ParameterNumberBoxHelper.CommitNumberChanged(sender, args.NewValue, _viewModel, ref _syncing);
    }

    private void Parameter_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _syncing || sender is not NumberBox box) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_viewModel is not null && box.FocusState == FocusState.Unfocused)
                ParameterNumberBoxHelper.CommitFromText(box, _viewModel, ref _syncing);
        });
    }

    private void ContourToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.IsSimpleContoursExpanded = !_viewModel.IsSimpleContoursExpanded;
    }

    private void ToggleIncludeSelected_Click(object sender, RoutedEventArgs e) =>
        _viewModel?.ToggleIncludeSelectedContoursCommand.Execute(null);

    private void SetOutside_Click(object sender, RoutedEventArgs e) =>
        _viewModel?.SetSelectedCutSideCommand.Execute(CutSide.Outside);

    private void SetInside_Click(object sender, RoutedEventArgs e) =>
        _viewModel?.SetSelectedCutSideCommand.Execute(CutSide.Inside);

    private void SwitchToAdvanced_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingInputs();
        _viewModel?.SetAdvancedModeCommand.Execute(true);
    }

    private void OpenCad_Click(object sender, RoutedEventArgs e) => OpenCadRequested?.Invoke(this, EventArgs.Empty);
    private void Generate_Click(object sender, RoutedEventArgs e) => GenerateRequested?.Invoke(this, EventArgs.Empty);
    private void PrintLabel_Click(object sender, RoutedEventArgs e) => PrintLabelRequested?.Invoke(this, EventArgs.Empty);
    private void HeroAction_Click(object sender, RoutedEventArgs e) => HeroActionRequested?.Invoke(this, EventArgs.Empty);
    private void LocateSelection_Click(object sender, RoutedEventArgs e) => LocateSelectionRequested?.Invoke(this, EventArgs.Empty);

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }
}
