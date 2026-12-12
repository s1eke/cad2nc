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
