using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Cad2Nc.App.Controls;
using Cad2Nc.App.Services;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace Cad2Nc.App;

public sealed partial class MainWindow
{
    private void QueueLayout()
    {
        if (_layoutQueued) return;
        _layoutQueued = true;
        DispatcherQueue.TryEnqueue(() => { _layoutQueued = false; ApplyLayout(); });
    }

    private void ApplyLayout()
    {
        var view = _session.CurrentView;
        var width = Root.ActualWidth;
        Root.RequestedTheme = view.Theme switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        ApplyTitleBarColors();
        UpdateModeFooterChrome();
        TitleBarView.UpdateResponsiveLayout(width);
        UpdateHeaderCommandWidth();
        ContourPanel.UpdateDetailMaxHeight(WorkArea.ActualHeight);

        var external = ViewModel.IsNcDocument;
        var advanced = ViewModel.IsAdvancedMode;
        var workbench = ViewModel.IsWorkbenchPage;
        var narrow = width is > 0 and < 900;
        var compact = width is >= 900 and < 1200;
        var band = narrow ? 0 : compact ? 1 : 2;
        if (band != _layoutBand)
        {
            ViewModel.NarrowActivePanel = narrow && external && ViewModel.IsResultsDrawerOpen ? "results" : null;
            _inspectionPanelOverride = null;
            _layoutBand = band;
        }

        var narrowPanel = ViewModel.NarrowActivePanel;
        if (!advanced && !external)
        {
            ContourPanel.Visibility = Visibility.Collapsed;
            ParameterPanel.Visibility = Visibility.Collapsed;
            LeftColumn.Width = new GridLength(0);
            LeftResize.Visibility = RightResize.Visibility = NcResize.Visibility = Visibility.Collapsed;
            ShowLeftButton.Visibility = ShowRightButton.Visibility = ShowNcDetailsButton.Visibility = Visibility.Collapsed;
            CompactNavigation.Visibility = Visibility.Collapsed;

            var dockVisible = workbench && (!narrow || narrowPanel == "simple");
            var drawerVisible = workbench && ViewModel.IsResultsDrawerOpen && (!narrow || narrowPanel == "results");
            var resultsOnly = drawerVisible && (ViewModel.IsResultsExpanded || narrow);
            var hasPlayback = _session.CanPlay || _session.IsBatchMode;
            if (!hasPlayback && ViewModel.IsSimplePlaybackOpen) ViewModel.IsSimplePlaybackOpen = false;
            var playbackVisible = workbench && hasPlayback && ViewModel.IsSimplePlaybackOpen && (!narrow || narrowPanel is null || narrowPanel == "results");
            var dockWidth = dockVisible ? (width > 0 ? Math.Clamp(width - 480, 320, 360) : 360) : 0;

            SimpleDock.Visibility = dockVisible ? Visibility.Visible : Visibility.Collapsed;
            RightColumn.Width = dockVisible ? (narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(dockWidth)) : new GridLength(0);
            CanvasColumn.Width = narrow && dockVisible ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            CanvasPanel.Visibility = !workbench || resultsOnly || (narrow && dockVisible) ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetRowSpan(CanvasPanel, 1);

            var anyBottom = drawerVisible || playbackVisible;
            ResultsDrawer.Visibility = anyBottom ? Visibility.Visible : Visibility.Collapsed;
            ResultsDrawer.SetLayoutMode(playbackVisible, drawerVisible, showStrip: false, narrow, ViewModel.IsResultsExpanded, isExternalNc: false);
            Grid.SetColumn(ResultsDrawer, 1);
            Grid.SetRow(ResultsDrawer, resultsOnly ? 0 : 2);
            Grid.SetRowSpan(ResultsDrawer, resultsOnly ? 3 : 1);

            var splitDrawer = drawerVisible && !resultsOnly;
            MainViewRow.Height = new GridLength(splitDrawer ? 1 - view.ResultHeightRatio : 1, GridUnitType.Star);
            ResultsRow.Height = splitDrawer ? new GridLength(view.ResultHeightRatio, GridUnitType.Star) : GridLength.Auto;
            ResultResize.Visibility = splitDrawer ? Visibility.Visible : Visibility.Collapsed;

            SimpleCompactNavigation.Visibility = workbench && narrow ? Visibility.Visible : Visibility.Collapsed;
            SimpleTabCanvasButton.IsChecked = narrow && narrowPanel is null && !drawerVisible;
            SimpleTabDockButton.IsChecked = narrow && narrowPanel == "simple";
            SimplePlaybackToggle.Visibility = workbench && hasPlayback ? Visibility.Visible : Visibility.Collapsed;
            SimplePlaybackToggle.IsChecked = ViewModel.IsSimplePlaybackOpen;
        }
        else
        {
            SimpleDock.Visibility = Visibility.Collapsed;
            SimpleCompactNavigation.Visibility = Visibility.Collapsed;
            SimplePlaybackToggle.Visibility = Visibility.Collapsed;

            var activeInspector = _inspectionPanelOverride switch { "left" => "Contours", "right" => "Parameters", _ => view.ActiveInspector };
            var leftVisible = workbench && !external && (narrow ? narrowPanel == "left"
                : compact ? activeInspector == "Contours" && (view.LeftPanelOpen || _inspectionPanelOverride == "left") : view.LeftPanelOpen || _inspectionPanelOverride == "left");
            var rightVisible = workbench && !external && (narrow ? narrowPanel == "right"
                : compact ? activeInspector == "Parameters" && (view.RightPanelOpen || _inspectionPanelOverride == "right") : view.RightPanelOpen || _inspectionPanelOverride == "right");
            var drawerVisible = workbench && ViewModel.IsResultsDrawerOpen && (!narrow || narrowPanel == "results");
            var resultsOnly = drawerVisible && (ViewModel.IsResultsExpanded || narrow);
            var leftWidth = leftVisible ? Math.Clamp(view.LeftWidth, 240, 400) : 0;
            var rightWidth = rightVisible ? Math.Clamp(view.RightWidth, 320, 480) : 0;
            var sidebarBudget = Math.Max(0, width - 32 - 520);
            var minLeft = leftVisible ? 240 : 0;
            var minRight = rightVisible ? 320 : 0;
            var extra = leftWidth + rightWidth - minLeft - minRight;
            if (!narrow && leftWidth + rightWidth > sidebarBudget && extra > 0)
            {
                var fraction = Math.Clamp((sidebarBudget - minLeft - minRight) / extra, 0, 1);
                leftWidth = minLeft + (leftWidth - minLeft) * fraction;
                rightWidth = minRight + (rightWidth - minRight) * fraction;
            }
            if (external && drawerVisible && !resultsOnly)
                rightWidth = Math.Min(_session.Store.NcReviewWidth, Math.Max(0, WorkArea.ActualWidth - 376));

            ContourPanel.Visibility = leftVisible ? Visibility.Visible : Visibility.Collapsed;
            ParameterPanel.Visibility = rightVisible ? Visibility.Visible : Visibility.Collapsed;
            LeftColumn.Width = leftVisible ? (narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(leftWidth)) : new GridLength(0);
            RightColumn.Width = rightWidth > 0 ? (narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(rightWidth)) : new GridLength(0);
            CanvasColumn.Width = narrow && (leftVisible || rightVisible) ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            CanvasPanel.Visibility = !workbench || resultsOnly || (narrow && (leftVisible || rightVisible)) ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetRowSpan(CanvasPanel, external ? 3 : 1);

            var stripVisible = workbench && advanced && !external && !drawerVisible && !(narrow && (leftVisible || rightVisible));
            var playbackVisible = workbench && !(narrow && (leftVisible || rightVisible)) && (!external || drawerVisible || !narrow);
            var anyResultsHost = drawerVisible || stripVisible || playbackVisible;
            ResultsDrawer.Visibility = anyResultsHost ? Visibility.Visible : Visibility.Collapsed;
            ResultsDrawer.SetLayoutMode(playbackVisible, drawerVisible, stripVisible, narrow, ViewModel.IsResultsExpanded, external);
            Grid.SetColumn(ResultsDrawer, external && !resultsOnly ? 2 : 1);
            Grid.SetRow(ResultsDrawer, external || resultsOnly ? 0 : 2);
            Grid.SetRowSpan(ResultsDrawer, external || resultsOnly ? 3 : 1);

            var splitDrawer = drawerVisible && !external && !resultsOnly;
            MainViewRow.Height = new GridLength(splitDrawer ? 1 - view.ResultHeightRatio : 1, GridUnitType.Star);
            ResultsRow.Height = splitDrawer ? new GridLength(view.ResultHeightRatio, GridUnitType.Star) : GridLength.Auto;
            ResultResize.Visibility = splitDrawer ? Visibility.Visible : Visibility.Collapsed;
            LeftResize.Visibility = leftVisible && !narrow ? Visibility.Visible : Visibility.Collapsed;
            RightResize.Visibility = rightVisible && !narrow ? Visibility.Visible : Visibility.Collapsed;
            NcResize.Visibility = external && drawerVisible && !resultsOnly ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetZIndex(NcResize, 2);

            CompactNavigation.Visibility = workbench && narrow ? Visibility.Visible : Visibility.Collapsed;
            PreviewPanelButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
            ContoursPanelButton.Visibility = ParametersPanelButton.Visibility = external ? Visibility.Collapsed : Visibility.Visible;
            ResultsPanelButton.Content = external ? "程序详情" : "结果";
            PreviewPanelButton.IsChecked = narrow && narrowPanel is null;
            ContoursPanelButton.IsChecked = narrow && narrowPanel == "left";
            ParametersPanelButton.IsChecked = narrow && narrowPanel == "right";
            ResultsPanelButton.IsChecked = narrow && drawerVisible;
            ShowLeftButton.Visibility = workbench && !external && !narrow && CanvasPanel.Visibility == Visibility.Visible && !leftVisible ? Visibility.Visible : Visibility.Collapsed;
            ShowRightButton.Visibility = workbench && !external && !narrow && CanvasPanel.Visibility == Visibility.Visible && !rightVisible ? Visibility.Visible : Visibility.Collapsed;
            ShowNcDetailsButton.Visibility = workbench && !advanced && external && !narrow && !drawerVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        SyncCanvasLayerToggles(view, external);
        QueueDefaultSceneFit();
        ScheduleTitleBarRegionsUpdate();
    }

    private void SyncCanvasLayerToggles(ViewState view, bool external)
    {
        SourceToggle.Visibility = FinishedToggle.Visibility = SourceLegend.Visibility = FinishedLegend.Visibility = external ? Visibility.Collapsed : Visibility.Visible;
        SourceToggle.IsChecked = view.ShowSource;
        FinishedToggle.IsChecked = view.ShowFinished;
        RapidToggle.IsChecked = view.ShowRapid;
        ToolpathToggle.IsChecked = view.ShowToolpaths;
        DirectionsToggle.IsChecked = view.ShowDirections;
        SourceLegend.IsChecked = view.ShowSource;
        FinishedLegend.IsChecked = view.ShowFinished;
        RapidLegend.IsChecked = view.ShowRapid;
        ToolpathLegend.IsChecked = view.ShowToolpaths;
        DirectionsLegend.IsChecked = view.ShowDirections;
        Preview.ShowSource = view.ShowSource;
        Preview.ShowFinished = view.ShowFinished;
        Preview.ShowRapid = view.ShowRapid;
        Preview.ShowDirections = view.ShowDirections;
        Preview.ShowToolpaths = view.ShowToolpaths;
    }

    private void UpdateModeFooterChrome()
    {
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        if (ViewModel.IsAdvancedMode)
        {
            if (resources.TryGetValue("EfModeSwitchActiveButtonStyle", out var active) && active is Style activeStyle)
                ModeSwitchButton.Style = activeStyle;
            ModeSwitchIcon.Glyph = "\uE72B";
            ToolTipService.SetToolTip(ModeSwitchButton, "返回精简高效的默认简单模式");
            AutomationProperties.SetName(ModeSwitchButton, "返回简单模式");
        }
        else
        {
            if (resources.TryGetValue("EfModeSwitchButtonStyle", out var normal) && normal is Style normalStyle)
                ModeSwitchButton.Style = normalStyle;
            ModeSwitchIcon.Glyph = "\uE9E9";
            ToolTipService.SetToolTip(ModeSwitchButton, "切换到高级模式（完整三栏布局、全部机床参数与批量轮廓工具）");
            AutomationProperties.SetName(ModeSwitchButton, "切换到高级模式");
        }
    }

    private void SyncCanvasScene(bool fit)
    {
        _syncingViewport = true;
        try { _sceneBuilder.SyncScene(Preview, ViewModel, fit); }
        finally { _syncingViewport = false; }
    }

    private void SyncPlaybackProgramToCanvas()
    {
        var program = _session.Playback.Program;
        if (ReferenceEquals(program, _canvasPlayback)) return;
        _canvasPlayback = program;
        var origin = _session.Plan?.Origin ?? _session.SelectedBatchProgram?.Plan.Origin;
        Preview.SetPlayback(program, new ScenePoint(origin?.X ?? 0, origin?.Y ?? 0), _session.IsNcDocument ? 0 : _session.Config.Tool.Diameter);
    }

    private void QueueDefaultSceneFit()
    {
        if (!_fitSceneAfterLayout || _sceneFitQueued || !ViewModel.IsWorkbenchPage || CanvasPanel.Visibility != Visibility.Visible) return;
        _sceneFitQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _sceneFitQueued = false;
            if (!_fitSceneAfterLayout || !ViewModel.IsWorkbenchPage || CanvasPanel.Visibility != Visibility.Visible) return;
            _syncingViewport = true;
            try
            {
                WorkArea.UpdateLayout();
                Preview.UpdateLayout();
                if (Preview.ActualWidth < 10 || Preview.ActualHeight < 10) return;
                var force = _forceFitAfterLayout;
                _fitSceneAfterLayout = false;
                _forceFitAfterLayout = false;
                if (!force && _session.Document is not null && _session.CurrentView.HasViewport) return;
                if (force && _session.Document is not null && _session.CurrentView.HasViewport)
                    _session.CurrentView = _session.CurrentView with { HasViewport = false };
                Preview.FitToContent();
            }
            finally { _syncingViewport = false; }
        });
    }
}
