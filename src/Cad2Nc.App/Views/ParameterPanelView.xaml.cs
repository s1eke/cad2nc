using System.ComponentModel;
using Cad2Nc.App.Services;
using Cad2Nc.Application.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Cad2Nc.App.Views;

public sealed partial class ParameterPanelView : UserControl
{
    private readonly Dictionary<string, NumberBox> _boxes;
    private WorkbenchViewModel? _viewModel;
    private bool _syncing = true;

    public ParameterPanelView()
    {
        InitializeComponent();
        StepDownBox.NumberFormatter = ParameterNumberBoxHelper.CreateTenthsFormatter();
        _boxes = new Dictionary<string, NumberBox>(StringComparer.Ordinal)
        {
            ["ToolNumber"] = ToolNumberBox, ["LengthOffset"] = LengthOffsetBox, ["Diameter"] = DiameterBox,
            ["SpindleSpeed"] = SpindleSpeedBox, ["CuttingFeed"] = CuttingFeedBox, ["CuttingDepth"] = CuttingDepthBox,
            ["EdgeAllowance"] = EdgeAllowanceBox, ["SafeZ"] = SafeZBox, ["PlungeFeed"] = PlungeFeedBox,
            ["LeaveSkin"] = StepDownBox, ["BoardThickness"] = BoardThicknessBox, ["RampLength"] = RampLengthBox,
            ["RampFeed"] = RampFeedBox, ["ParkX"] = ParkXBox, ["ParkY"] = ParkYBox, ["ParkZ"] = ParkZBox,
            ["ManualOriginX"] = ManualOriginXBox, ["ManualOriginY"] = ManualOriginYBox
        };
    }

    public WorkbenchViewModel? ViewModel => _viewModel;

    public event EventHandler? CollapseRequested;

    public void Initialize(WorkbenchViewModel viewModel)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel = viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Bindings.Update();
        SyncEditorsFromViewModel();
    }

    public void CommitPendingInputs(DependencyObject? clickedOutsideSource = null)
    {
        if (_viewModel is null || _syncing || !_viewModel.AreParametersEnabled) return;
        if (clickedOutsideSource is null || (ToolTypeBox.FocusState != FocusState.Unfocused && !IsDescendantOf(clickedOutsideSource, ToolTypeBox)))
            CommitToolType();

        foreach (var box in _boxes.Values)
        {
            if (box.FocusState == FocusState.Unfocused) continue;
            if (clickedOutsideSource is not null && IsDescendantOf(clickedOutsideSource, box)) continue;
            ParameterNumberBoxHelper.CommitFromText(box, _viewModel, ref _syncing);
        }
    }

    public void FocusField(string field)
    {
        if (ParameterTarget(field) is not { } target) return;
        if (target.Group is not null) target.Group.IsExpanded = true;
        var focusControl = field == "SheetContourId" && SheetContourBox.Visibility != Visibility.Visible
            ? (OriginModeBox.IsEnabled ? (FrameworkElement)OriginModeBox : MachineParametersExpander)
            : target.Control;
        DispatcherQueue.TryEnqueue(() =>
        {
            focusControl.StartBringIntoView();
            focusControl.Focus(FocusState.Programmatic);
        });
    }

    private (Expander? Group, FrameworkElement Control)? ParameterTarget(string field)
    {
        if (field == "LeaveSkin") return (null, StepDownBox);
        var group = field switch
        {
            "BoardThickness" or "ZReference" or "Profile" or "OriginMode" or "SheetContourId" or "ManualOrigin" or "ManualOriginX" or "ManualOriginY" => MachineParametersExpander,
            "ToolNumber" or "LengthOffset" or "Diameter" or "ToolType" => ToolParametersExpander,
            "SpindleSpeed" or "CuttingFeed" or "PlungeFeed" => CommonParametersExpander,
            "CuttingDepth" or "SafeZ" or "EntryMode" or "RampLength" or "RampFeed" => PlungeParametersExpander,
            "ToolChange" or "ParkX" or "ParkY" or "ParkZ" => MachineOutputExpander,
            _ => DirectionParametersExpander
        };
        FrameworkElement? control = field switch
        {
            "ToolType" => ToolTypeBox,
            "SpindleDirection" => SpindleDirectionBox,
            "CutDirection" => CutDirectionBox,
            "Profile" => MachineProfileBox,
            "ZReference" => ZReferenceBox,
            "OriginMode" => OriginModeBox,
            "SheetContourId" => SheetContourBox,
            "ManualOrigin" => ManualOriginXBox,
            "EntryMode" => EntryModeBox,
            "ToolChange" => ToolChangeBox,
            _ => _boxes.GetValueOrDefault(field)
        };
        return control is null ? null : (group, control);
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkbenchViewModel.Config)
            or nameof(WorkbenchViewModel.Workpiece)
            or nameof(WorkbenchViewModel.ValidationErrors)
            or nameof(WorkbenchViewModel.AreParametersEnabled)
            or nameof(WorkbenchViewModel.ToolType))
        {
            SyncEditorsFromViewModel();
        }
    }

    private void SyncEditorsFromViewModel()
    {
        if (_viewModel is null) return;
        _syncing = true;
        try
        {
            foreach (var box in _boxes.Values)
                ParameterNumberBoxHelper.SyncFromViewModel(box, _viewModel, ref _syncing);
            if (ToolTypeBox.Text != _viewModel.ToolType && ToolTypeBox.FocusState == FocusState.Unfocused)
                ToolTypeBox.Text = _viewModel.ToolType;
        }
        finally { _syncing = false; }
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

    private void ToolType_LostFocus(object sender, RoutedEventArgs e) => CommitToolType();

    private void ToolType_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) CommitToolType();
    }

    private void CommitToolType()
    {
        if (_viewModel is null || _syncing || !ToolTypeBox.IsEnabled) return;
        var text = ToolTypeBox.Text ?? "";
        if (text != _viewModel.ToolType)
            _viewModel.ToolType = text;
    }

    private void Collapse_Click(object sender, RoutedEventArgs e) => CollapseRequested?.Invoke(this, EventArgs.Empty);

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }
}
