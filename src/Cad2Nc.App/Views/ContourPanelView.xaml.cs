using System.Collections.Specialized;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cad2Nc.App.Views;

public sealed partial class ContourPanelView : UserControl
{
    private WorkbenchViewModel? _viewModel;
    private bool _syncingSelection;

    public ContourPanelView() => InitializeComponent();

    public WorkbenchViewModel? ViewModel => _viewModel;

    public event EventHandler? CollapseRequested;
    public event EventHandler? LocateSelectionRequested;

    public void Initialize(WorkbenchViewModel viewModel)
    {
        if (_viewModel is not null)
        {
            _viewModel.SelectedContourIds.CollectionChanged -= SelectedContourIds_Changed;
            _viewModel.ContourFilterApplied -= ContourFilterApplied_Handler;
        }
        _viewModel = viewModel;
        _viewModel.SelectedContourIds.CollectionChanged += SelectedContourIds_Changed;
        _viewModel.ContourFilterApplied += ContourFilterApplied_Handler;
        Bindings.Update();
        SyncListSelectionFromViewModel();
    }

    public void UpdateDetailMaxHeight(double workAreaHeight)
    {
        if (workAreaHeight > 0)
            ContourSelectionDetails.MaxHeight = Math.Clamp(workAreaHeight - 360, 80, 260);
    }

    public void FocusContourList() =>
        DispatcherQueue.TryEnqueue(() => ContourList.Focus(FocusState.Programmatic));

    public void FocusCutSideControl()
    {
        if (ContourSelectionDetails.Visibility != Visibility.Visible)
        {
            FocusContourList();
            return;
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            SelectedOutsideButton.StartBringIntoView();
            SelectedOutsideButton.Focus(FocusState.Programmatic);
        });
    }

    public void ScrollContourIntoView(ContourRow row) => ContourList.ScrollIntoView(row);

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
            var current = ContourList.SelectedItems.OfType<ContourRow>().Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            if (desired.SetEquals(current)) return;
            ContourList.SelectedItems.Clear();
            foreach (var row in _viewModel.FilteredContours)
            {
                if (desired.Contains(row.Id))
                    ContourList.SelectedItems.Add(row);
            }
        }
        finally { _syncingSelection = false; }
    }

    private void ContourList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null || _syncingSelection || _viewModel.IsFilteringContours) return;
        _syncingSelection = true;
        try
        {
            var ids = ContourList.SelectedItems.OfType<ContourRow>().Select(r => r.Id).ToArray();
            _viewModel.SetSelectedContours(ids);
        }
        finally { _syncingSelection = false; }
    }

    private void AllMode_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.ShowToolpathOrder = false;
    }

    private void OrderMode_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.ShowToolpathOrder = _viewModel.CanShowToolpathOrder;
    }

    private void SetOutside_Click(object sender, RoutedEventArgs e) => SetSide(CutSide.Outside);
    private void SetInside_Click(object sender, RoutedEventArgs e) => SetSide(CutSide.Inside);

    private void SetSide(CutSide side)
    {
        if (_viewModel is null || !_viewModel.CanEditContours) return;
        if (!_viewModel.HasSelectedContours)
        {
            _viewModel.ShowNotice("先选中轮廓", "在列表或画布中选中要修改的轮廓。Ctrl / Shift 可多选。", NoticeSeverity.Info);
            return;
        }
        _viewModel.SetSelectedCutSideCommand.Execute(side);
    }

    private void Collapse_Click(object sender, RoutedEventArgs e) => CollapseRequested?.Invoke(this, EventArgs.Empty);
    private void LocateSelection_Click(object sender, RoutedEventArgs e) => LocateSelectionRequested?.Invoke(this, EventArgs.Empty);
    private void Settings_Click(object sender, RoutedEventArgs e) => _viewModel?.NavigateCommand.Execute(AppPage.Settings);
}
