using System.ComponentModel;
using System.Diagnostics;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Cad2Nc.App.Views;

public sealed partial class ResultsDrawerView : UserControl
{
    private WorkbenchViewModel? _viewModel;
    private DispatcherQueueTimer? _playbackTimer;
    private readonly Stopwatch _playbackClock = new();
    private TimeSpan _lastPlaybackTick;
    private bool _syncingPlayback;
    private bool _syncingRoute;
    private IReadOnlyList<string>? _shownNcLines;
    private NcPreviewRow[] _ncRows = [];
    private Brush? _activeNcBrush, _activeNcMarkerBrush, _clearNcBrush;
    private int _activeNcLine = -1;
    private long _lastNcScroll;

    public ResultsDrawerView()
    {
        InitializeComponent();
        ResultTabs.SelectedItem = DiagnosticTab;
        PlaybackProgress.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _viewModel?.Playback.Pause()), true);
    }

    public WorkbenchViewModel? ViewModel => _viewModel;

    public event EventHandler<NcPlaybackFrame?>? PlaybackFrameUpdated;
    public event EventHandler? PlaybackProgramChanged;
    public event EventHandler<IReadOnlyList<string>>? LocateContoursRequested;
    public event EventHandler? BatchBoardSelectionChanged;
    public event EventHandler<WorkbenchResultRoute>? OpenRouteRequested;
    public event EventHandler? CloseDrawerRequested;
    public event EventHandler? ExpandToggleRequested;

    public void Initialize(WorkbenchViewModel viewModel)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel.Session.PropertyChanged -= Session_PropertyChanged;
            _viewModel.Playback.PropertyChanged -= Playback_PropertyChanged;
        }
        _viewModel = viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.Session.PropertyChanged += Session_PropertyChanged;
        _viewModel.Playback.PropertyChanged += Playback_PropertyChanged;

        _playbackTimer ??= CreatePlaybackTimer();
        Bindings.Update();
        SyncNcLines();
        SyncBatchList();
        SyncSelectedTab();
        UpdatePlaybackSliderAndHighlight();
    }

    public void StopPlaybackTimer()
    {
        _playbackTimer?.Stop();
        _playbackClock.Stop();
    }

    public void SetLayoutMode(bool showPlayback, bool showDrawer, bool showStrip, bool isNarrow, bool isExpanded, bool isExternalNc)
    {
        PlaybackBar.Visibility = showPlayback ? Visibility.Visible : Visibility.Collapsed;
        ReviewPanel.Visibility = showDrawer ? Visibility.Visible : Visibility.Collapsed;
        ResultStrip.Visibility = showStrip ? Visibility.Visible : Visibility.Collapsed;
        DrawerBodyRow.Height = showDrawer ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ExpandResultsButton.Content = isExpanded ? "返回预览" : "大视图";
        ExpandResultsButton.Visibility = isNarrow ? Visibility.Collapsed : Visibility.Visible;
        CloseResultsButton.Content = isExternalNc ? "查看预览" : "收起";
    }

    private DispatcherQueueTimer CreatePlaybackTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(1000d / 30);
        timer.Tick += (_, _) =>
        {
            if (_viewModel is null) return;
            if (!_viewModel.Session.CanPlay) { _viewModel.Playback.Pause(); return; }
            var now = _playbackClock.Elapsed;
            var elapsed = now - _lastPlaybackTick;
            _lastPlaybackTick = now;
            _viewModel.Playback.Advance(elapsed);
            UpdatePlaybackSliderAndHighlight();
        };
        return timer;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null) return;
        if (e.PropertyName == nameof(WorkbenchViewModel.ActiveResultRoute))
            SyncSelectedTab();
        else if (e.PropertyName is nameof(WorkbenchViewModel.PlaybackState) or nameof(WorkbenchViewModel.IsBatchMode))
            UpdatePlaybackSliderAndHighlight();
    }

    private void Session_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null) return;
        if (e.PropertyName == nameof(WorkbenchSession.NcLines))
            SyncNcLines();
        if (e.PropertyName is nameof(WorkbenchSession.BatchResult) or nameof(WorkbenchSession.SelectedBatchProgram))
            SyncBatchList();
    }

    private void Playback_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel is null) return;
        if (e.PropertyName == nameof(NcPlaybackController.IsPlaying))
        {
            if (_viewModel.Playback.IsPlaying)
            {
                _playbackClock.Restart();
                _lastPlaybackTick = TimeSpan.Zero;
                _playbackTimer?.Start();
                if (_viewModel.IsSimpleMode && !_viewModel.IsNcDocument && !_viewModel.IsSimplePlaybackOpen)
                    _viewModel.IsSimplePlaybackOpen = true;
            }
            else
            {
                StopPlaybackTimer();
            }
        }
        if (e.PropertyName == nameof(NcPlaybackController.Program))
            PlaybackProgramChanged?.Invoke(this, EventArgs.Empty);
        UpdatePlaybackSliderAndHighlight();
    }

    private void SyncNcLines()
    {
        if (_viewModel is null) return;
        var lines = _viewModel.Session.NcLines;
        if (ReferenceEquals(lines, _shownNcLines)) return;
        _shownNcLines = lines;
        _activeNcBrush ??= new SolidColorBrush(ColorHelper.FromArgb(0x26, 0xFF, 0xFA, 0x00));
        _activeNcMarkerBrush ??= new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xFF, 0xFA, 0x00));
        _clearNcBrush ??= new SolidColorBrush(Colors.Transparent);
        _ncRows = lines.Select((code, index) => new NcPreviewRow(code, index + 1, _activeNcBrush, _activeNcMarkerBrush, _clearNcBrush)).ToArray();
        _activeNcLine = -1;
        NcList.ItemsSource = _ncRows;
    }

    private void SyncBatchList()
    {
        if (_viewModel is null) return;
        BatchBoardList.ItemsSource = _viewModel.Session.BatchResult?.Programs;
    }

    private void SyncSelectedTab()
    {
        if (_viewModel is null || _syncingRoute) return;
        _syncingRoute = true;
        try
        {
            ResultTabs.SelectedItem = _viewModel.ActiveResultRoute switch
            {
                WorkbenchResultRoute.Diagnostics => DiagnosticTab,
                WorkbenchResultRoute.Code => NcCodeTab,
                WorkbenchResultRoute.ProgramParameters when _viewModel.IsNcDocument => NcParametersTab,
                _ => SummaryTab
            };
        }
        finally { _syncingRoute = false; }
    }

    private void ResultTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null || _syncingRoute) return;
        _syncingRoute = true;
        try
        {
            _viewModel.ActiveResultRoute = ResultTabs.SelectedItem switch
            {
                var item when ReferenceEquals(item, DiagnosticTab) => WorkbenchResultRoute.Diagnostics,
                var item when ReferenceEquals(item, NcCodeTab) => WorkbenchResultRoute.Code,
                var item when ReferenceEquals(item, NcParametersTab) => WorkbenchResultRoute.ProgramParameters,
                _ => WorkbenchResultRoute.Summary
            };
        }
        finally { _syncingRoute = false; }
    }

    private void UpdatePlaybackSliderAndHighlight()
    {
        if (_viewModel is null) return;
        var playback = _viewModel.Playback;
        _syncingPlayback = true;
        try { PlaybackProgress.Value = playback.Progress * 100d; }
        finally { _syncingPlayback = false; }

        var frame = _viewModel.IsBatchOverviewPlayback ? null : playback.Frame;
        PlaybackFrameUpdated?.Invoke(this, frame);

        var line = frame?.Motion.LineIndex ?? -1;
        if (line != _activeNcLine)
        {
            if (_activeNcLine >= 0 && _activeNcLine < _ncRows.Length) _ncRows[_activeNcLine].IsActive = false;
            _activeNcLine = line;
            if (line >= 0 && line < _ncRows.Length)
            {
                _ncRows[line].IsActive = true;
                if (ReviewPanel.Visibility == Visibility.Visible && ReferenceEquals(ResultTabs.SelectedItem, NcCodeTab))
                {
                    var timestamp = Environment.TickCount64;
                    if (!playback.IsPlaying || timestamp - _lastNcScroll >= 200)
                    {
                        NcList.ScrollIntoView(_ncRows[line], ScrollIntoViewAlignment.Leading);
                        _lastNcScroll = timestamp;
                    }
                }
            }
        }
    }

    private void PlaybackProgress_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingPlayback || _viewModel is null || !_viewModel.Session.CanPlay) return;
        _viewModel.Playback.Pause();
        _viewModel.Playback.Seek(e.NewValue / 100d);
        UpdatePlaybackSliderAndHighlight();
    }

    private void NcLine_Click(object sender, ItemClickEventArgs e)
    {
        if (_viewModel is null || !_viewModel.Session.CanPlay || e.ClickedItem is not NcPreviewRow row ||
            _viewModel.Playback.Program is not { } program) return;
        _viewModel.Playback.Pause();
        var motion = program.Motions.FirstOrDefault(m => m.LineIndex >= row.LineNumber - 1);
        var seconds = motion?.StartSeconds ?? program.DurationSeconds;
        _viewModel.Playback.Seek(program.DurationSeconds <= 0 ? 0 : seconds / program.DurationSeconds);
        UpdatePlaybackSliderAndHighlight();
    }

    private void CopyNc_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || !_viewModel.CanCopyNc) return;
        try
        {
            var code = _viewModel.Session.NcCode;
            var data = new DataPackage();
            data.SetText(code);
            Clipboard.SetContent(data);
            _viewModel.ShowNotice("已复制 NC", $"共 {NumberInputNormalizer.CountCodeLines(code)} 行", NoticeSeverity.Success);
        }
        catch (Exception error)
        {
            _viewModel.ShowNotice("无法复制 NC", $"剪贴板暂时不可用，请稍后重试。（{error.Message}）", NoticeSeverity.Error);
        }
    }

    private void LocateDiagnostic_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DiagnosticGroupItem diagnostic || !diagnostic.HasContours) return;
        LocateContoursRequested?.Invoke(this, diagnostic.ContourIds);
    }

    private void LocateDiagnosticSource_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || (sender as FrameworkElement)?.DataContext is not DiagnosticGroupItem diagnostic || !diagnostic.HasSourceLines) return;
        _viewModel.ActiveResultRoute = WorkbenchResultRoute.Code;
        var line = diagnostic.SourceLineIndices[0];
        if (line < 0 || line >= NcList.Items.Count) return;
        var row = NcList.Items[line];
        NcList.SelectedItems.Clear();
        NcList.SelectedItems.Add(row);
        NcList.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
        NcList.Focus(FocusState.Programmatic);
    }

    private void BatchBoard_Click(object sender, ItemClickEventArgs e)
    {
        if (_viewModel is null || e.ClickedItem is not BatchNcProgram program) return;
        if (!_viewModel.IsBatchMode || _viewModel.Session.HasStalePlan)
        {
            _viewModel.ShowNotice("刀路已过期", "设置已变化，请重新生成刀路后再切换母板预览。", NoticeSeverity.Warning);
            return;
        }
        _viewModel.SelectBatchProgramCommand.Execute(program.SheetContourId);
        OpenRouteRequested?.Invoke(this, WorkbenchResultRoute.Code);
        BatchBoardSelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ClearBatchBoard_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.SelectBatchProgramCommand.Execute(null);
        BatchBoardSelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ResultShortcut_Click(object sender, RoutedEventArgs e)
    {
        var route = ((sender as FrameworkElement)?.Tag as string) switch
        {
            "Code" => WorkbenchResultRoute.Code,
            "Diagnostics" => WorkbenchResultRoute.Diagnostics,
            _ => WorkbenchResultRoute.Summary
        };
        OpenRouteRequested?.Invoke(this, route);
    }

    private void OpenDrawer_Click(object sender, RoutedEventArgs e) =>
        OpenRouteRequested?.Invoke(this, WorkbenchResultRoute.Summary);

    private void CloseResults_Click(object sender, RoutedEventArgs e) => CloseDrawerRequested?.Invoke(this, EventArgs.Empty);
    private void ExpandResults_Click(object sender, RoutedEventArgs e) => ExpandToggleRequested?.Invoke(this, EventArgs.Empty);
}

public sealed class NcPreviewRow(string code, int lineNumber, Brush activeBrush, Brush markerBrush, Brush clearBrush) : ObservableObject
{
    private bool active;
    public string Code { get; } = code;
    public int LineNumber { get; } = lineNumber;
    public bool IsActive
    {
        get => active;
        set
        {
            if (SetProperty(ref active, value))
            {
                OnPropertyChanged(nameof(ActiveBackground));
                OnPropertyChanged(nameof(ActiveMarkerBrush));
            }
        }
    }
    public Brush ActiveBackground => IsActive ? activeBrush : clearBrush;
    public Brush ActiveMarkerBrush => IsActive ? markerBrush : clearBrush;
}
