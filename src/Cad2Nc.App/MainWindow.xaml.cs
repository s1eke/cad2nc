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

public sealed partial class MainWindow : Window
{
    private readonly WorkbenchSession _session;
    private readonly FileOpenGate _openGate = new();
    private readonly CadSceneBuilder _sceneBuilder = new();
    private readonly WinUiFileDialogService _dialogs;
    private readonly WinUiDocumentWorkflowService _workflow;
    private readonly WinUiPrintingService _printing;

    private CadDocument? _trackedDocument;
    private NcDocument? _trackedNcDocument;
    private NcPlaybackProgram? _canvasPlayback;
    private string? _inspectionPanelOverride;
    private string? _presentedValidationField;
    private int _layoutBand = -1;
    private double _ncWidthBeforeDrag;
    private bool _rootLoaded;
    private bool _syncingViewport;
    private bool _fitSceneAfterLayout;
    private bool _forceFitAfterLayout;
    private bool _sceneFitQueued;
    private bool _layoutQueued;

    public WorkbenchViewModel ViewModel { get; }

    public MainWindow()
    {
        _session = new WorkbenchSession(CreateUserStore());
        ViewModel = new WorkbenchViewModel(_session);
        InitializeComponent();

        _dialogs = new WinUiFileDialogService(this, Root, ViewModel.Gate);
        _workflow = new WinUiDocumentWorkflowService(ViewModel, _dialogs, _openGate, () => CommitPendingInputs());
        _printing = new WinUiPrintingService(this, _dialogs, ViewModel);

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "CAD2NC.ico"));
        InitializeTitleBar();
        ConfigureInitialBounds();
        InitializeViews();
        WireEventsAndAccelerators();

        ApplyLayout();
        SyncCanvasScene(fit: false);
        SyncPlaybackProgramToCanvas();
        SyncNoticeBar();
    }

    private static UserStore CreateUserStore()
    {
        var directory = Environment.GetEnvironmentVariable("CAD2NC_SETTINGS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory)) return new();
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("CAD2NC_SETTINGS_DIRECTORY 须为完整路径。");
        return new(directory);
    }

    private void ConfigureInitialBounds()
    {
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var initialWidth = (int)Math.Min(1440 * dpi, workArea.Width - 24 * dpi);
        var initialHeight = (int)Math.Min(940 * dpi, workArea.Height - 24 * dpi);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(Math.Max(480, initialWidth), Math.Max(360, initialHeight)));
        AppWindow.Move(new Windows.Graphics.PointInt32(
            workArea.X + (workArea.Width - initialWidth) / 2,
            workArea.Y + (workArea.Height - initialHeight) / 2));
    }

    private void InitializeViews()
    {
        TitleBarView.Initialize(ViewModel);
        ContourPanel.Initialize(ViewModel);
        ParameterPanel.Initialize(ViewModel);
        SimpleDock.Initialize(ViewModel);
        ResultsDrawer.Initialize(ViewModel);
        GuidePage.Initialize(ViewModel);
        SettingsPage.Initialize(ViewModel);

        TitleBarView.OpenCadRequested += (_, _) => _ = RunGuardedAsync(() => _workflow.OpenWithPickerAsync(task: false), "文件未打开");
        TitleBarView.OpenTaskRequested += (_, _) => _ = RunGuardedAsync(() => _workflow.OpenWithPickerAsync(task: true), "文件未打开");
        TitleBarView.OpenRecentRequested += (_, path) => _ = RunGuardedAsync(() => _workflow.RequestOpenAsync(FileOpenRequest.FromPaths([path], allowTask: true)), "文件未打开");
        TitleBarView.SaveRequested += (_, _) => _ = RunGuardedAsync(() => _workflow.SaveOrExportFileAsync(nc: false, forcePicker: false), "保存失败");
        TitleBarView.SaveAsRequested += (_, _) => _ = RunGuardedAsync(() => _workflow.SaveOrExportFileAsync(nc: false, forcePicker: true), "保存失败");
        TitleBarView.GenerateRequested += (_, _) => _ = RunGuardedAsync(GenerateAsync, "无法生成完整刀路");
        TitleBarView.ExportRequested += (_, _) => _ = RunGuardedAsync(() => _workflow.SaveOrExportFileAsync(nc: true, forcePicker: false), "导出失败");
        TitleBarView.ExportAsRequested += (_, _) => _ = RunGuardedAsync(() => _workflow.SaveOrExportFileAsync(nc: true, forcePicker: true), "导出失败");
        TitleBarView.BatchExportRequested += (_, _) => _ = RunGuardedAsync(_workflow.BatchExportAsync, "批量导出失败");
        TitleBarView.PrintLabelRequested += (_, _) => _ = RunGuardedAsync(_printing.PrintLabelsAsync, "无法打印标签");
        TitleBarView.ShowResultsRequested += (_, route) => OpenResultsPanel(route);

        ContourPanel.CollapseRequested += (_, _) => ToggleLeftPanel();
        ContourPanel.LocateSelectionRequested += (_, _) => FocusSelectionOnCanvas();
        ParameterPanel.CollapseRequested += (_, _) => ToggleRightPanel();

        SimpleDock.OpenCadRequested += (_, _) => _ = RunGuardedAsync(() => _workflow.OpenWithPickerAsync(task: false), "文件未打开");
        SimpleDock.GenerateRequested += (_, _) => _ = RunGuardedAsync(GenerateAsync, "无法生成完整刀路");
        SimpleDock.PrintLabelRequested += (_, _) => _ = RunGuardedAsync(_printing.PrintLabelsAsync, "无法打印标签");
        SimpleDock.HeroActionRequested += (_, _) => _ = RunGuardedAsync(ExecuteSimpleHeroActionAsync, "操作失败");
        SimpleDock.LocateSelectionRequested += (_, _) => FocusSelectionOnCanvas();

        ResultsDrawer.GenerateRequested += (_, _) => _ = RunGuardedAsync(GenerateAsync, "无法生成完整刀路");
        ResultsDrawer.PlaybackFrameUpdated += (_, frame) => Preview.UpdatePlayback(frame);
        ResultsDrawer.PlaybackProgramChanged += (_, _) => SyncPlaybackProgramToCanvas();
        ResultsDrawer.LocateContoursRequested += (_, ids) => LocateContours(ids);
        ResultsDrawer.BatchBoardSelectionChanged += (_, _) => { CadSceneBuilder.SyncFocus(Preview, ViewModel); ApplyLayout(); };
        ResultsDrawer.OpenRouteRequested += (_, route) => OpenResultsPanel(route);
        ResultsDrawer.CloseDrawerRequested += (_, _) => { ViewModel.CloseResultsDrawerCommand.Execute(null); ApplyLayout(); };
        ResultsDrawer.ExpandToggleRequested += (_, _) => { ViewModel.IsResultsExpanded = !ViewModel.IsResultsExpanded; ViewModel.IsResultsDrawerOpen = true; ApplyLayout(); };

        GuidePage.LocateFieldRequested += (_, field) => LocateGuideField(field);
        SettingsPage.ChooseDirectoryRequested += (_, nc) => _ = RunGuardedAsync(() => _workflow.ChooseSettingsDirectoryAsync(nc), "目录未保存");
        SettingsPage.OpenDirectoryRequested += (_, nc) => _ = RunGuardedAsync(() => _workflow.OpenSettingsDirectoryAsync(nc), "无法打开文件夹");
        SettingsPage.ImportConfigRequested += (_, _) => _ = RunGuardedAsync(_workflow.ImportConfigAsync, "配置未导入");
        SettingsPage.ExportConfigRequested += (_, _) => _ = RunGuardedAsync(_workflow.ExportConfigAsync, "配置未导出");
        SettingsPage.SaveStartupRequested += (_, _) => { CommitPendingInputs(); ViewModel.ClearSettingsError(); if (ViewModel.SaveStartupConfigCommand.CanExecute(null)) ViewModel.SaveStartupConfigCommand.Execute(null); };
        SettingsPage.ResetDefaultsRequested += (_, _) => { ViewModel.ClearSettingsError(); if (ViewModel.RestoreDefaultsCommand.CanExecute(null)) ViewModel.RestoreDefaultsCommand.Execute(null); };

        NoticeToast.ActionClicked += (_, target) => _ = HandleNoticeActionAsync(target);
        NoticeToast.DismissRequested += (_, _) => ViewModel.DismissNoticeCommand.Execute(null);
    }

    private void WireEventsAndAccelerators()
    {
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.SelectedContourIds.CollectionChanged += SelectedContourIds_Changed;
        ViewModel.RecoveryNavigationRequested += ViewModel_RecoveryNavigationRequested;
        _session.StateCommitted += Session_StateCommitted;
        _session.LayoutChanged += (_, _) => QueueLayout();

        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Root_PointerPressed), handledEventsToo: true);
        Preview.ContourPicked += Canvas_Picked;
        Preview.CoordinateChanged += (_, point) =>
        {
            if (_session.Playback.Frame is null)
                PlaybackPositionText.Text = $"X {point.X - _sceneBuilder.DisplayOrigin.X:0.000}  Y {point.Y - _sceneBuilder.DisplayOrigin.Y:0.000}  mm";
        };
        Preview.ViewportChanged += (_, view) =>
        {
            if (!_syncingViewport && _session.Document is not null)
                _session.CurrentView = _session.CurrentView with { CenterX = view.CenterX, CenterY = view.CenterY, Scale = view.Scale, HasViewport = true };
        };
        Preview.AutoFitReset += (_, _) =>
        {
            if (_session.Document is not null && _session.CurrentView.HasViewport)
                _session.CurrentView = _session.CurrentView with { HasViewport = false };
        };

        Root.Loaded += async (_, _) =>
        {
            if (_rootLoaded) return;
            _rootLoaded = true;
            ApplyLayout();
            var pending = _openGate.MarkReady(out var rejected);
            if (pending is not null) await _workflow.OpenReservedAsync(pending);
            if (rejected) _workflow.ShowOpenInProgress();
        };
        Root.SizeChanged += (_, _) => ApplyLayout();
        Root.ActualThemeChanged += (_, _) => ApplyTitleBarColors();
        AppWindow.Closing += Window_Closing;
        Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated) DropHighlight.Visibility = Visibility.Collapsed; };
        Closed += (_, _) =>
        {
            NoticeToast.Dispose();
            ResultsDrawer.StopPlaybackTimer();
            _printing.Dispose();
            ViewModel.Dispose();
            _session.Dispose();
            try { _session.Store.Save(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Preview.ReleaseResources();
        };

        AddAccelerator(VirtualKey.O, VirtualKeyModifiers.Control, () => _workflow.OpenWithPickerAsync(task: false));
        AddAccelerator(VirtualKey.S, VirtualKeyModifiers.Control, () => _workflow.SaveOrExportFileAsync(nc: false, forcePicker: false));
        AddAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control, () => { if (ViewModel.UndoCommand.CanExecute(null)) ViewModel.UndoCommand.Execute(null); return Task.CompletedTask; });
        AddAccelerator(VirtualKey.Y, VirtualKeyModifiers.Control, () => { if (ViewModel.RedoCommand.CanExecute(null)) ViewModel.RedoCommand.Execute(null); return Task.CompletedTask; });
        AddAccelerator(VirtualKey.F5, VirtualKeyModifiers.None, GenerateAsync);
    }

    internal void HandleActivation(FileOpenRequest request)
    {
        if (ViewModel.Gate.IsClosingApproved) return;
        if (_rootLoaded)
        {
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
            Activate();
            _ = SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        }
        if (!request.IsActivationOnly) _ = _workflow.RequestOpenAsync(request);
    }

    private void AddAccelerator(VirtualKey key, VirtualKeyModifiers modifiers, Func<Task> action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += async (_, args) =>
        {
            args.Handled = true;
            await RunGuardedAsync(action, "操作失败");
        };
        Root.KeyboardAccelerators.Add(accelerator);
    }

    private async Task RunGuardedAsync(Func<Task> action, string failureTitle)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { ViewModel.ShowNotice(failureTitle, error.Message, NoticeSeverity.Error); }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkbenchViewModel.WindowTitle))
            Title = ViewModel.WindowTitle;
        else if (e.PropertyName == nameof(WorkbenchViewModel.CurrentNotice))
            SyncNoticeBar();
        else if (e.PropertyName == nameof(WorkbenchViewModel.ValidationErrors))
            PresentFirstValidationError();
        else if (e.PropertyName is nameof(WorkbenchViewModel.ActivePage)
            or nameof(WorkbenchViewModel.IsAdvancedMode)
            or nameof(WorkbenchViewModel.IsResultsDrawerOpen)
            or nameof(WorkbenchViewModel.IsResultsExpanded)
            or nameof(WorkbenchViewModel.IsSimplePlaybackOpen)
            or nameof(WorkbenchViewModel.NarrowActivePanel)
            or nameof(WorkbenchViewModel.Theme)
            or nameof(WorkbenchViewModel.IsNcDocument)
            or nameof(WorkbenchViewModel.HasDocument))
        {
            QueueLayout();
        }
    }

    private void Session_StateCommitted(object? sender, EventArgs e)
    {
        var docChanged = !ReferenceEquals(_trackedDocument, _session.Document);
        var ncChanged = !ReferenceEquals(_trackedNcDocument, _session.NcDocument);
        if (docChanged)
        {
            _trackedDocument = _session.Document;
            if (_session.Document is not null)
                _fitSceneAfterLayout = !_session.CurrentView.HasViewport;
        }
        if (ncChanged)
        {
            _trackedNcDocument = _session.NcDocument;
            if (_session.IsNcDocument)
                _fitSceneAfterLayout = true;
        }
        SyncCanvasScene(docChanged || ncChanged);
        SyncPlaybackProgramToCanvas();
        if (docChanged && _session.Document is not null && _session.CurrentView.HasViewport)
        {
            _syncingViewport = true;
            try { Preview.RestoreViewport(new CanvasViewport(_session.CurrentView.CenterX, _session.CurrentView.CenterY, _session.CurrentView.Scale)); }
            finally { _syncingViewport = false; }
        }
        QueueLayout();
    }

    private void SelectedContourIds_Changed(object? sender, NotifyCollectionChangedEventArgs e) =>
        CadSceneBuilder.SyncFocus(Preview, ViewModel);

    private void ViewModel_RecoveryNavigationRequested(object? sender, RecoveryNavigationEventArgs e)
    {
        var target = e.Target;
        if (ViewModel.IsSimpleMode && target.Field is { } simpleField && ParameterCatalog.IsSimpleCoreField(simpleField))
        {
            if (Root.ActualWidth < 900) ViewModel.NarrowActivePanel = "simple";
            ApplyLayout();
            SimpleDock.FocusField(simpleField);
            return;
        }

        _inspectionPanelOverride = target.OpenContoursPanel ? "left" : "right";
        if (Root.ActualWidth < 900) ViewModel.NarrowActivePanel = _inspectionPanelOverride;
        ApplyLayout();

        if (target.OpenContoursPanel)
        {
            if (!target.ContourIds.IsDefaultOrEmpty &&
                ViewModel.FilteredContours.FirstOrDefault(r => target.ContourIds.Contains(r.Id)) is { } firstRow)
                ContourPanel.ScrollContourIntoView(firstRow);
            if (target.Field == "CutSide") ContourPanel.FocusCutSideControl();
            else ContourPanel.FocusContourList();
        }
        else if (target.Field is { } field)
        {
            ParameterPanel.FocusField(field);
        }
    }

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

    private void SyncNoticeBar() => NoticeToast.Show(ViewModel.CurrentNotice);

    private async Task HandleNoticeActionAsync(string target)
    {
        if (target == "retry:nc") await RunGuardedAsync(() => _workflow.SaveOrExportFileAsync(nc: true, forcePicker: true), "导出失败");
        else if (target == "retry:task") await RunGuardedAsync(() => _workflow.SaveOrExportFileAsync(nc: false, forcePicker: true), "保存失败");
        else if (target.StartsWith("dir:", StringComparison.Ordinal))
            await RunGuardedAsync(() => _dialogs.OpenDirectoryAsync(target[4..]), "无法打开文件夹");
    }

    private void PresentFirstValidationError()
    {
        var field = ViewModel.ValidationErrors.Keys.FirstOrDefault();
        if (field is null) { _presentedValidationField = null; return; }
        if (field == _presentedValidationField) return;
        _presentedValidationField = field;
        if (ViewModel.IsSimpleMode) SimpleDock.FocusField(field);
        else ParameterPanel.FocusField(field);
    }

    private void CommitPendingInputs(DependencyObject? clickedOutsideSource = null)
    {
        ParameterPanel.CommitPendingInputs(clickedOutsideSource);
        SimpleDock.CommitPendingInputs(clickedOutsideSource);
    }

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel.Gate.IsConfigurationBlocked) return;
        CommitPendingInputs(e.OriginalSource as DependencyObject);
    }

    private void Canvas_Picked(object? sender, ContourPickedEventArgs args)
    {
        var sheet = args.SheetId ?? args.Id;
        if (_session.IsBatchMode && !_session.HasStalePlan && _session.BatchResult?.Programs.Any(p =>
                string.Equals(p.SheetContourId, sheet, StringComparison.Ordinal)) == true)
        {
            ViewModel.SelectBatchProgramCommand.Execute(sheet);
            if (args.SheetId is null)
            {
                OpenResultsPanel(WorkbenchResultRoute.Code);
                return;
            }
        }
        var row = _session.Contours.FirstOrDefault(c => c.Id == args.Id);
        if (row is null) return;
        if (!ViewModel.FilteredContours.Contains(row))
        {
            ViewModel.ShowToolpathOrder = false;
            ViewModel.ContourSearchText = "";
            ViewModel.SelectedLayerFilter = WorkbenchViewModel.AllLayersLabel;
        }
        var ids = args.ExtendSelection ? ViewModel.SelectedContourIds.ToList() : new List<string>();
        if (args.ExtendSelection && ids.Contains(row.Id)) ids.Remove(row.Id);
        else if (!ids.Contains(row.Id)) ids.Add(row.Id);
        ViewModel.SetSelectedContours(ids);
        ContourPanel.ScrollContourIntoView(row);
        SimpleDock.ScrollContourIntoView(row);
    }

    private void LocateContours(IReadOnlyList<string> ids)
    {
        ViewModel.ShowToolpathOrder = false;
        ViewModel.ContourSearchText = "";
        ViewModel.SelectedLayerFilter = WorkbenchViewModel.AllLayersLabel;
        ViewModel.SetSelectedContours(ids);
        FocusSelectionOnCanvas();
    }

    private void FocusSelectionOnCanvas()
    {
        ViewModel.IsResultsExpanded = false;
        ViewModel.NarrowActivePanel = null;
        ApplyLayout();
        DispatcherQueue.TryEnqueue(() => { Preview.UpdateLayout(); Preview.FitToSelection(); });
    }

    private void LocateGuideField(string field)
    {
        if (ViewModel.IsSimpleMode)
        {
            if (field == "Contours")
            {
                ViewModel.IsSimpleContoursExpanded = true;
                if (Root.ActualWidth < 900) ViewModel.NarrowActivePanel = "simple";
                ViewModel.NavigateCommand.Execute(AppPage.Workbench);
                SimpleDock.FocusField("Contours");
                return;
            }
            if (ParameterCatalog.IsSimpleCoreField(field))
            {
                if (Root.ActualWidth < 900) ViewModel.NarrowActivePanel = "simple";
                ViewModel.NavigateCommand.Execute(AppPage.Workbench);
                SimpleDock.FocusField(field);
                return;
            }
            ViewModel.SetAdvancedModeCommand.Execute(true);
        }
        var side = field is "Contours" or "CutSide" ? "left" : "right";
        _inspectionPanelOverride = side;
        ViewModel.NarrowActivePanel = side;
        ViewModel.NavigateCommand.Execute(AppPage.Workbench);
        ApplyLayout();
        if (field is "Contours" or "CutSide") ContourPanel.FocusContourList();
        else ParameterPanel.FocusField(field);
    }

    private void OpenResultsPanel(WorkbenchResultRoute? route)
    {
        ViewModel.IsResultsDrawerOpen = true;
        if (route is { } r) ViewModel.ActiveResultRoute = r;
        if (Root.ActualWidth < 900) ViewModel.NarrowActivePanel = "results";
        ViewModel.NavigateCommand.Execute(AppPage.Workbench);
        ApplyLayout();
    }

    private void ToggleLeftPanel()
    {
        _inspectionPanelOverride = null;
        var open = ContourPanel.Visibility != Visibility.Visible;
        if (Root.ActualWidth < 900) { ViewModel.NarrowActivePanel = open ? "left" : null; ApplyLayout(); return; }
        _session.CurrentView = _session.CurrentView with { LeftPanelOpen = open, ActiveInspector = "Contours" };
    }

    private void ToggleRightPanel()
    {
        if (ViewModel.IsNcDocument) return;
        _inspectionPanelOverride = null;
        var open = ParameterPanel.Visibility != Visibility.Visible;
        if (Root.ActualWidth < 900) { ViewModel.NarrowActivePanel = open ? "right" : null; ApplyLayout(); return; }
        _session.CurrentView = _session.CurrentView with { RightPanelOpen = open, ActiveInspector = "Parameters" };
    }

    private void ToggleLeft_Click(object sender, RoutedEventArgs e) => ToggleLeftPanel();
    private void ToggleRight_Click(object sender, RoutedEventArgs e) => ToggleRightPanel();
    private void Fit_Click(object sender, RoutedEventArgs e)
    {
        _syncingViewport = true;
        try
        {
            if (_session.Document is not null && _session.CurrentView.HasViewport)
                _session.CurrentView = _session.CurrentView with { HasViewport = false };
            Preview.FitToContent();
        }
        finally { _syncingViewport = false; }
    }
    private void FitCutting_Click(object sender, RoutedEventArgs e)
    {
        if (!Preview.FitToCuttingArea())
            ViewModel.ShowNotice("未找到切削轨迹", "当前 NC 没有可预览的进给运动。", NoticeSeverity.Info);
    }
    private void LocateSelection_Click(object sender, RoutedEventArgs e) => FocusSelectionOnCanvas();
    private void ShowResults_Click(object sender, RoutedEventArgs e) => OpenResultsPanel(ViewModel.IsNcDocument ? null : WorkbenchResultRoute.Summary);
    private void ShowPreview_Click(object sender, RoutedEventArgs e) { ViewModel.NarrowActivePanel = null; ViewModel.IsResultsExpanded = false; ViewModel.NavigateCommand.Execute(AppPage.Workbench); ApplyLayout(); }
    private void ShowContours_Click(object sender, RoutedEventArgs e) { if (ViewModel.IsNcDocument) return; _inspectionPanelOverride = null; if (Root.ActualWidth < 900) ViewModel.NarrowActivePanel = "left"; else _session.CurrentView = _session.CurrentView with { ActiveInspector = "Contours", LeftPanelOpen = true }; ViewModel.NavigateCommand.Execute(AppPage.Workbench); ApplyLayout(); }
    private void ShowParameters_Click(object sender, RoutedEventArgs e) { if (ViewModel.IsNcDocument) return; _inspectionPanelOverride = null; if (Root.ActualWidth < 900) ViewModel.NarrowActivePanel = "right"; else _session.CurrentView = _session.CurrentView with { ActiveInspector = "Parameters", RightPanelOpen = true }; ViewModel.NavigateCommand.Execute(AppPage.Workbench); ApplyLayout(); }
    private void SimpleTabCanvas_Click(object sender, RoutedEventArgs e) { ViewModel.NarrowActivePanel = null; ViewModel.IsResultsExpanded = false; ViewModel.IsResultsDrawerOpen = false; ApplyLayout(); }
    private void SimpleTabDock_Click(object sender, RoutedEventArgs e) { if (ViewModel.IsNcDocument) return; ViewModel.NarrowActivePanel = "simple"; ViewModel.IsResultsExpanded = false; ViewModel.IsResultsDrawerOpen = false; ApplyLayout(); }
    private void SimplePlaybackToggle_Click(object sender, RoutedEventArgs e) { ViewModel.IsSimplePlaybackOpen = SimplePlaybackToggle.IsChecked == true; ApplyLayout(); }
    private void ModeSwitch_Click(object sender, RoutedEventArgs e) { CommitPendingInputs(); if (ViewModel.ToggleModeCommand.CanExecute(null)) ViewModel.ToggleModeCommand.Execute(null); }
    private void OpenCad_Click(object sender, RoutedEventArgs e) => _ = RunGuardedAsync(() => _workflow.OpenWithPickerAsync(task: false), "文件未打开");
    private void OpenTask_Click(object sender, RoutedEventArgs e) => _ = RunGuardedAsync(() => _workflow.OpenWithPickerAsync(task: true), "文件未打开");
    private void WorkArea_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyLayout();

    private void Layers_Changed(object sender, RoutedEventArgs e) =>
        _session.CurrentView = _session.CurrentView with
        {
            ShowSource = SourceToggle.IsChecked, ShowFinished = FinishedToggle.IsChecked,
            ShowRapid = RapidToggle.IsChecked, ShowToolpaths = ToolpathToggle.IsChecked, ShowDirections = DirectionsToggle.IsChecked
        };

    private void Legend_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string layer } button) return;
        var enabled = button.IsChecked == true;
        var view = _session.CurrentView;
        _session.CurrentView = layer switch
        {
            "Source" => view with { ShowSource = enabled }, "Finished" => view with { ShowFinished = enabled },
            "Toolpath" => view with { ShowToolpaths = enabled }, "Rapid" => view with { ShowRapid = enabled },
            "Directions" => view with { ShowDirections = enabled }, _ => view
        };
    }

    private void LeftResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (ContourPanel.Visibility == Visibility.Visible)
            _session.CurrentView = _session.CurrentView with { LeftWidth = Math.Clamp(LeftColumn.ActualWidth + e.HorizontalChange, 240, 400) };
    }

    private void RightResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (ParameterPanel.Visibility == Visibility.Visible)
            _session.CurrentView = _session.CurrentView with { RightWidth = Math.Clamp(RightColumn.ActualWidth - e.HorizontalChange, 320, 480) };
    }

    private void ResultsResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (Root.ActualWidth < 900 || WorkArea.ActualHeight <= 0) return;
        _session.CurrentView = _session.CurrentView with
        {
            ResultHeightRatio = Math.Clamp(_session.CurrentView.ResultHeightRatio - e.VerticalChange / Math.Max(1, WorkArea.ActualHeight - ResultResize.ActualHeight), .22, .55)
        };
    }

    private void NcResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!ViewModel.IsNcDocument || Root.ActualWidth < 900) return;
        if (_ncWidthBeforeDrag == 0)
        {
            _ncWidthBeforeDrag = _session.Store.NcReviewWidth;
            _session.Store.NcReviewWidth = RightColumn.ActualWidth;
        }
        _session.Store.NcReviewWidth -= e.HorizontalChange;
        ApplyLayout();
    }

    private void NcResize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_ncWidthBeforeDrag == 0) return;
        if (e.Canceled)
        {
            _session.Store.NcReviewWidth = _ncWidthBeforeDrag;
            _ncWidthBeforeDrag = 0;
            ApplyLayout();
            return;
        }
        try { _session.Store.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _session.Store.NcReviewWidth = _ncWidthBeforeDrag;
            ViewModel.ShowNotice("阅读布局未保存", error.Message, NoticeSeverity.Warning);
            ApplyLayout();
        }
        finally { _ncWidthBeforeDrag = 0; }
    }

    private async Task GenerateAsync()
    {
        if (ViewModel.Gate.IsConfigurationBlocked) return;
        CommitPendingInputs();
        if (!_session.CanGenerate) return;
        ViewModel.DismissNoticeCommand.Execute(null);
        try { await _session.GenerateAsync(); }
        catch (Exception error) { ViewModel.ShowNotice("无法生成完整刀路", error.Message, NoticeSeverity.Error); }
        finally
        {
            var succeeded = _session.GenerationOutcome == GenerationOutcome.Succeeded &&
                (_session.Plan is not null || _session.IsBatchMode) && !_session.HasStalePlan;
            var ui = ViewModel.UiState;
            ViewModel.IsResultsDrawerOpen = ui.ResultRoute == WorkbenchResultRoute.Diagnostics;
            ViewModel.ActiveResultRoute = ui.ResultRoute;
            if (ViewModel.IsResultsDrawerOpen && Root.ActualWidth < 900) ViewModel.NarrowActivePanel = "results";
            else if (!ViewModel.IsResultsDrawerOpen && ViewModel.NarrowActivePanel == "results") ViewModel.NarrowActivePanel = null;
            if (succeeded)
            {
                _fitSceneAfterLayout = true;
                _forceFitAfterLayout = true;
            }
            ApplyLayout();
        }
    }

    private async Task ExecuteSimpleHeroActionAsync()
    {
        if (_session.IsBusy) { ViewModel.CancelOperationCommand.Execute(null); return; }
        if (ViewModel.IsNcDocument) { ViewModel.TogglePlaybackCommand.Execute(null); return; }
        if (!ViewModel.HasDocument) { await _workflow.OpenWithPickerAsync(task: false); return; }
        CommitPendingInputs();
        if (_session.CanExport && !_session.HasStalePlan)
            await _workflow.SaveOrExportFileAsync(nc: true, forcePicker: false);
        else
            await GenerateAsync();
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var available = !_openGate.IsBusy && ViewModel.Gate.CanOpenFile;
        e.AcceptedOperation = available && e.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None;
        DropHighlight.Visibility = e.AcceptedOperation == DataPackageOperation.Copy ? Visibility.Visible : Visibility.Collapsed;
        e.DragUIOverride.Caption = available ? "松开以打开一份 DWG / DXF / NC" : "当前打开流程尚未结束，请稍后重试";
        e.DragUIOverride.IsCaptionVisible = true;
    }

    private void Root_DragLeave(object sender, DragEventArgs e)
    {
        var position = e.GetPosition(Root);
        if (position.X <= 0 || position.Y <= 0 || position.X >= Root.ActualWidth || position.Y >= Root.ActualHeight || ReferenceEquals(e.OriginalSource, Root))
            DropHighlight.Visibility = Visibility.Collapsed;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        DropHighlight.Visibility = Visibility.Collapsed;
        if (!ViewModel.Gate.CanOpenFile || !_openGate.TryBegin()) { _workflow.ShowOpenInProgress(); return; }
        using var openLease = ViewModel.Gate.TryEnter(UiInteractionScope.FileOpen);
        try
        {
            FileOpenRequest request;
            var deferral = e.GetDeferral();
            try
            {
                if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                    request = new(null, Error: "请拖入一个 DWG、DXF 或 NC 文件。");
                else
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    request = items.Count == 1 && items[0] is StorageFile file
                        ? FileOpenRequest.FromPaths([file.Path])
                        : new(null, Error: "一次只能拖入一个 DWG、DXF 或 NC 文件，不支持文件夹或多个文件。");
                }
            }
            catch (Exception error) { request = new(null, Error: $"无法读取拖入的文件：{error.Message}"); }
            finally { deferral.Complete(); }

            if (!request.IsValid) { ViewModel.ShowNotice("文件未打开", request.Error!, NoticeSeverity.Warning); return; }
            await _workflow.OpenConfirmedAsync(request);
        }
        catch (Exception error) { ViewModel.ShowNotice("文件未打开", error.Message, NoticeSeverity.Error); }
        finally { _openGate.Complete(); }
    }

    private async void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (ViewModel.Gate.IsClosingApproved) return;
        args.Cancel = true;
        if (!ViewModel.Gate.CanCloseWindow || _openGate.IsBusy) return;
        CommitPendingInputs();
        using var closeLease = ViewModel.Gate.TryEnter(UiInteractionScope.Closing);
        if (closeLease is null) return;
        try
        {
            if (await _workflow.ConfirmDiscardAsync()) { ViewModel.Gate.ApproveClosing(); Close(); }
        }
        catch (Exception error) { ViewModel.ShowNotice("窗口尚未关闭", error.Message, NoticeSeverity.Error); }
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr hwnd);
}
