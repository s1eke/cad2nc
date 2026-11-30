using Cad2Nc.Application;
using Cad2Nc.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Cad2Nc.App;

public sealed partial class MainWindow
{
    private static readonly SolidColorBrush SimplePillBorderBrush = new(ColorHelper.FromArgb(255, 0x3A, 0x3A, 0x3A));
    private static readonly SolidColorBrush SimplePillFgBrush = new(ColorHelper.FromArgb(255, 0xC8, 0xC8, 0xC8));
    private static readonly SolidColorBrush AdvancedPillAccentBrush = new(ColorHelper.FromArgb(255, 0xFF, 0xFA, 0x00));
    private static readonly SolidColorBrush AlertDangerLightBrush = new(ColorHelper.FromArgb(255, 0xB3, 0x26, 0x1E));
    private static readonly SolidColorBrush AlertDangerDarkBrush = new(ColorHelper.FromArgb(255, 0xFF, 0x8A, 0x7A));

    private sealed record SimpleAlertRecoveryTarget(string? Field, bool OpenContoursPanel, string[] ContourIds);

    private static bool IsSimpleCoreField(string? field) =>
        field is "Profile" or "BoardThickness" or "CuttingDepth" or "LeaveSkin" or "Diameter";

    private static bool RequiresAdvancedRecoveryField(string? field) =>
        !string.IsNullOrWhiteSpace(field) && !IsSimpleCoreField(field) && field != "PrioritizePartStability";

    private bool _resultsExpanded, _showToolpathOrder, _refiltering, _simpleContoursExpanded, _simplePlaybackOpen;
    private double _ncWidthBeforeDrag;

    private void UpdateModeChrome()
    {
        if (ModeSwitchButton is null) return;
        var resources = Microsoft.UI.Xaml.Application.Current.Resources;
        if (IsAdvancedMode)
        {
            if (resources.TryGetValue("EfModeSwitchActiveButtonStyle", out var activeStyleObj) && activeStyleObj is Style activeStyle)
                ModeSwitchButton.Style = activeStyle;
            ModeSwitchIcon.Glyph = "\uE72B";
            ModeSwitchText.Text = "返回简单模式";
            ToolTipService.SetToolTip(ModeSwitchButton, "返回精简高效的默认简单模式");
            AutomationProperties.SetName(ModeSwitchButton, "返回简单模式");
            SimpleModeIndicatorText.Text = "高级模式";
            SimpleModeIndicator.BorderBrush = AdvancedPillAccentBrush;
            SimpleModeIndicatorText.Foreground = AdvancedPillAccentBrush;
        }
        else
        {
            if (resources.TryGetValue("EfModeSwitchButtonStyle", out var defaultStyleObj) && defaultStyleObj is Style defaultStyle)
                ModeSwitchButton.Style = defaultStyle;
            ModeSwitchIcon.Glyph = "\uE9E9";
            ModeSwitchText.Text = "高级模式";
            ToolTipService.SetToolTip(ModeSwitchButton, "切换到高级模式（完整三栏布局、全部机床参数与批量轮廓工具）");
            AutomationProperties.SetName(ModeSwitchButton, "切换到高级模式");
            SimpleModeIndicatorText.Text = "简单模式";
            SimpleModeIndicator.BorderBrush = SimplePillBorderBrush;
            SimpleModeIndicatorText.Foreground = SimplePillFgBrush;
        }
    }

    private void SetAdvancedMode(bool advanced, bool persist = true)
    {
        CommitPendingParameterInputs();
        var changed = _session.Store.AdvancedMode != advanced;
        _session.Store.AdvancedMode = advanced;
        if (persist && changed)
        {
            try { _session.Store.Save(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { ShowNotice("模式偏好未保存", error.Message, InfoBarSeverity.Warning); }
        }
        _narrowPanel = null;
        _shownConfig = null;
        Refresh();
        ScheduleTitleBarRegionsUpdate();
    }

    private void ModeSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (ConfigurationActionBlocked) return;
        SetAdvancedMode(!IsAdvancedMode);
    }

    private void SwitchToAdvanced_Click(object sender, RoutedEventArgs e)
    {
        if (ConfigurationActionBlocked) return;
        SetAdvancedMode(true);
    }

    private void SimpleTabCanvas_Click(object sender, RoutedEventArgs e)
    {
        _narrowPanel = null;
        _resultsExpanded = false;
        _showResults = false;
        ApplyView();
    }

    private void SimpleTabDock_Click(object sender, RoutedEventArgs e)
    {
        if (_session.IsNcDocument) return;
        _narrowPanel = "simple";
        _resultsExpanded = false;
        _showResults = false;
        ApplyView();
    }

    private void SimplePlaybackToggle_Click(object sender, RoutedEventArgs e)
    {
        _simplePlaybackOpen = SimplePlaybackToggle.IsChecked == true;
        ApplyView();
    }

    private void SimpleContourToggle_Click(object sender, RoutedEventArgs e)
    {
        _simpleContoursExpanded = !_simpleContoursExpanded;
        RefreshSimpleDock();
    }

    private void SimpleIncludeSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing || ConfigurationActionBlocked || _session.IsNcDocument) return;
        var selected = ContourList.SelectedItems.OfType<ContourRow>().ToArray();
        if (selected.Length == 0) return;
        var target = !selected.All(c => c.IsIncluded);
        _session.SetIncluded(selected.Select(c => c.Id), target);
        RefreshContourSelection();
        RefreshSimpleDock();
    }

    private void SimplePreviewNc_Click(object sender, RoutedEventArgs e)
    {
        if (_showResults)
        {
            _showResults = false;
            _resultsExpanded = false;
            if (_narrowPanel == "results") _narrowPanel = null;
        }
        else
        {
            _showResults = true;
            if (_session.IsNcDocument || _session.NcLines.Count > 0)
                SelectResultRoute(WorkbenchResultRoute.Code);
            else if (_diagnosticGroups.Count > 0)
                SelectResultRoute(WorkbenchResultRoute.Diagnostics);
            else
                SelectResultRoute(WorkbenchResultRoute.Summary);
            if (Root.ActualWidth < 900) _narrowPanel = "results";
        }
        ApplyView();
        RefreshSimpleDock();
    }

    private void SimpleAlertAction_Click(object sender, RoutedEventArgs e)
    {
        var errors = _session.ValidationErrors;
        if (errors.Count > 0)
        {
            var firstField = errors.Keys.First();
            if (IsSimpleCoreField(firstField))
            {
                FocusParameter(firstField);
                return;
            }
            if (_diagnosticGroups.Count > 0)
            {
                OpenDiagnosticsReview();
                return;
            }
            SimpleAlertAdvanced_Click(sender, e);
            return;
        }
        OpenDiagnosticsReview();
    }

    private void SimpleAlertAdvanced_Click(object sender, RoutedEventArgs e)
    {
        if (ConfigurationActionBlocked) return;
        var multiBoard = _session.Document is { } doc && ToolpathPlanner.FindSheetCandidates(doc).Count > 1;
        var target = ResolveSimpleAlertAdvancedTarget(multiBoard);
        SetAdvancedMode(true);
        if (target is null) return;
        if (target.OpenContoursPanel)
        {
            _inspectionPanelOverride = "left";
            if (Root.ActualWidth < 900) _narrowPanel = "left";
            else _session.CurrentView = _session.CurrentView with
            {
                ActiveInspector = "Contours",
                LeftPanelOpen = true
            };
            ApplyView();
            if (target.ContourIds.Length > 0)
            {
                ContourSearch.Text = "";
                LayerFilter.SelectedIndex = 0;
                Refilter();
                ContourList.SelectedItems.Clear();
                ContourRow? firstRow = null;
                foreach (var row in _filteredContours.Where(c => target.ContourIds.Contains(c.Id)))
                {
                    firstRow ??= row;
                    ContourList.SelectedItems.Add(row);
                }
                if (firstRow is not null) ContourList.ScrollIntoView(firstRow);
                SetPreviewFocus();
                RefreshContourSelection();
                if (target.Field == "CutSide" && ContourSelectionDetails.Visibility == Visibility.Visible)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        SelectedOutsideButton.StartBringIntoView();
                        SelectedOutsideButton.Focus(FocusState.Programmatic);
                    });
                    return;
                }
            }
            DispatcherQueue.TryEnqueue(() => ContourList.Focus(FocusState.Programmatic));
            return;
        }

        _inspectionPanelOverride = "right";
        if (Root.ActualWidth < 900) _narrowPanel = "right";
        else _session.CurrentView = _session.CurrentView with
        {
            ActiveInspector = "Parameters",
            RightPanelOpen = true
        };
        ApplyView();
        if (target.Field is { } field)
            FocusParameter(field);
    }

    private Diagnostic? SelectPrimarySimpleDiagnostic()
    {
        if (_session.Diagnostics.Count == 0) return null;
        return _session.Diagnostics
            .OrderByDescending(d => d.Severity == DiagnosticSeverity.Error ? 3
                : d.Severity == DiagnosticSeverity.Warning && d.RequiresConfirmation ? 2
                : d.Severity == DiagnosticSeverity.Warning ? 1
                : 0)
            .FirstOrDefault();
    }

    private SimpleAlertRecoveryTarget? ResolveSimpleAlertAdvancedTarget(bool multiBoard)
    {
        foreach (var field in _session.ValidationErrors.Keys)
        {
            if (RequiresAdvancedRecoveryField(field))
                return new(field, field is "Contours" or "CutSide", []);
        }

        foreach (var diagnostic in _session.Diagnostics
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .OrderByDescending(d => d.Severity == DiagnosticSeverity.Error ? 2 : d.RequiresConfirmation ? 1 : 0))
        {
            var isBatchIssue = diagnostic.Code.StartsWith("batch.", StringComparison.Ordinal);
            if (isBatchIssue || (multiBoard && diagnostic.RelatedField == "SheetContourId"))
            {
                var ids = diagnostic.ContourIds.ToArray();
                var openContours = ids.Length > 0 || diagnostic.RelatedField == "Contours";
                return new(diagnostic.RelatedField ?? "SheetContourId", openContours, ids);
            }
            if (RequiresAdvancedRecoveryField(diagnostic.RelatedField))
            {
                var ids = diagnostic.ContourIds.ToArray();
                var openContours = diagnostic.RelatedField is "CutSide" or "Contours";
                return new(diagnostic.RelatedField, openContours, ids);
            }
        }

        if (multiBoard && _session.GenerationOutcome == GenerationOutcome.Failed)
            return new("SheetContourId", false, []);

        return null;
    }

    private static string FormatSimpleAlertHeadline(Diagnostic diagnostic)
    {
        var raw = diagnostic.Code switch
        {
            "reader.unsupported" => "CAD 兼容性提示：部分实体未完全识别，请对照原图核对",
            "reader.reference" => "CAD 非图形对象与引用提示",
            _ => diagnostic.Message.Replace("open or invalid linework", "未闭合或无效边线", StringComparison.Ordinal)
        };
        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var first = lines.Length > 0 ? lines[0] : raw.Trim();
        if (first.Length > 120) return first[..119].TrimEnd() + "…";
        return lines.Length > 1 ? first + "…" : first;
    }

    private static string? ResolveSimpleAlertRemedy(Diagnostic diagnostic)
    {
        if (!string.IsNullOrWhiteSpace(diagnostic.Remedy))
            return diagnostic.Remedy.Trim();
        return diagnostic.Code switch
        {
            "geometry.isolated_conflict" => "已自动隔离冲突区域并提取其余轮廓；点击「查看详情」核对坐标与隔离内容。",
            "geometry.multi_z_projected" => "不同标高的图形已投影到 XY 平面；请点击「查看详情」确认轮廓位置无误。",
            "geometry.proxy_skipped" => "已跳过图纸中的自定义代理对象；请点击「查看详情」对照原图确认无遗漏零件。",
            "geometry.unresolved_xref" => "已跳过未解析的外部参照 (XREF)；请点击「查看详情」确认是否需要补全图纸。",
            "geometry.cross_layer_duplicate" => "已自动合并跨图层重复轮廓；请点击「查看详情」核对保留图层。",
            "geometry.open_linework" => "未闭合边线未生成轮廓；点击「查看详情」查看涉及图层与数量。",
            "geometry.ignored" => "非加工实体已忽略；点击「查看详情」确认没有遗漏需要切割的图形。",
            "geometry.no_contours" => "未识别到闭合加工轮廓；点击「查看详情」排查未闭合边线或冲突区域。",
            "plan.stable_sheet_unknown" => "未能唯一识别母板边界，可切到高级模式手动指定母板。",
            "batch.no_programs" => "请检查各母板内的轮廓勾选状态，或切到高级模式排查母板设置。",
            "nested_outside" => "请确认嵌套轮廓是独立零件还是内孔；可切到高级模式调整加工侧。",
            _ => null
        };
    }

    private static string? ResolveValidationRemedy(string field, bool hasConfirmationWarnings)
    {
        var baseRemedy = field switch
        {
            "SheetContourId" => "可在高级模式中指定母板轮廓，或改用「手动原点」/「刀路包围框」原点。",
            "ManualOrigin" or "ManualOriginX" or "ManualOriginY" => "可在高级模式中填写 CAD 手动原点坐标，或切换 XY 原点方式。",
            _ when !IsSimpleCoreField(field) => "该参数属于高级参数，可切换到高级模式直接定位修正。",
            _ => null
        };
        if (!hasConfirmationWarnings) return baseRemedy;
        return baseRemedy is null
            ? "另有导入核对提示，可点击「查看详情」。"
            : baseRemedy + " 另有导入核对提示，可点击「查看详情」。";
    }

    private void ApplySimpleAlertAccent(bool isError)
    {
        if (SimpleAlertAccentBar is null) return;
        if (isError)
            SimpleAlertAccentBar.Background = Root.ActualTheme == ElementTheme.Dark ? AlertDangerDarkBrush : AlertDangerLightBrush;
        else
            SimpleAlertAccentBar.ClearValue(Border.BackgroundProperty);
    }

    private async void SimpleHeroAction_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_session.IsBusy)
            {
                _session.Cancel();
                return;
            }
            if (_session.IsNcDocument)
            {
                Playback_Click(sender, e);
                return;
            }
            if (_session.Document is null)
            {
                await OpenCadAsync();
                return;
            }
            CommitPendingParameterInputs();
            if (_session.CanExport && !_session.HasStalePlan)
            {
                await SaveFileAsync(true, false);
                return;
            }
            await GenerateAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ShowNotice("操作失败", error.Message, InfoBarSeverity.Error); }
    }

    private void ApplyView()
    {
        var view = _session.CurrentView;
        var width = Root.ActualWidth;
        Root.RequestedTheme = view.Theme switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        ApplyTitleBarColors();
        var external = _session.IsNcDocument;
        var advanced = IsAdvancedMode;
        var narrow = width is > 0 and < 900;
        var compact = width is >= 900 and < 1200;
        var band = narrow ? 0 : compact ? 1 : 2;
        if (band != _layoutBand)
        {
            _narrowPanel = narrow && external && _showResults ? "results" : null;
            _inspectionPanelOverride = null;
            _layoutBand = band;
        }
        var workbench = _page == AppPage.Workbench;
        // Keep the virtualized list usable when a short window also shows selection details.
        ContourSelectionDetails.MaxHeight = Math.Clamp(WorkArea.ActualHeight - 360, 80, 260);
        UpdateHeaderCommandWidth();
        BrandName.Visibility = width is > 0 and < 580 ? Visibility.Collapsed : Visibility.Visible;
        SimpleModeIndicator.Visibility = width is > 0 and < 680 ? Visibility.Collapsed : Visibility.Visible;
        DocumentTitle.Visibility = width is > 0 and < 900 ? Visibility.Collapsed : Visibility.Visible;
        SelectionHeader.Visibility = workbench && advanced && !external && width >= 1100 ? Visibility.Visible : Visibility.Collapsed;
        ResultContextHeader.Visibility = workbench && advanced && width >= 650 ? Visibility.Visible : Visibility.Collapsed;
        NextActionText.Visibility = workbench && advanced && width >= 1400 ? Visibility.Visible : Visibility.Collapsed;

        if (!advanced && !external)
        {
            LeftPanel.Visibility = Visibility.Collapsed;
            RightPanel.Visibility = Visibility.Collapsed;
            LeftColumn.Width = new GridLength(0);
            LeftResize.Visibility = Visibility.Collapsed;
            RightResize.Visibility = Visibility.Collapsed;
            NcResize.Visibility = Visibility.Collapsed;
            ShowLeftButton.Visibility = Visibility.Collapsed;
            ShowRightButton.Visibility = Visibility.Collapsed;
            ShowNcDetailsButton.Visibility = Visibility.Collapsed;
            ResultStrip.Visibility = Visibility.Collapsed;
            ResultStripRow.Height = new GridLength(0);
            CompactNavigation.Visibility = Visibility.Collapsed;

            var dockVisible = workbench && (!narrow || _narrowPanel == "simple");
            var resultsVisible = workbench && _showResults && (!narrow || _narrowPanel == "results");
            var resultsOnly = resultsVisible && (_resultsExpanded || narrow);
            var dockWidth = dockVisible ? (width > 0 ? Math.Clamp(width - 480, 320, 360) : 360) : 0;

            SimpleWorkbenchDock.Visibility = dockVisible ? Visibility.Visible : Visibility.Collapsed;
            RightColumn.Width = dockVisible ? (narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(dockWidth)) : new GridLength(0);
            CanvasColumn.Width = narrow && dockVisible ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            CanvasPanel.Visibility = !workbench || resultsOnly || (narrow && dockVisible) ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetRowSpan(CanvasPanel, 1);
            ReviewPanel.Visibility = resultsVisible ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(ReviewPanel, 1);
            Grid.SetRow(ReviewPanel, resultsOnly ? 0 : 2);
            Grid.SetRowSpan(ReviewPanel, resultsOnly ? 4 : 1);
            var drawer = resultsVisible && !resultsOnly;
            MainViewRow.Height = new GridLength(drawer ? 1 - view.ResultHeightRatio : 1, GridUnitType.Star);
            ResultsRow.Height = drawer ? new GridLength(view.ResultHeightRatio, GridUnitType.Star) : new GridLength(0);
            ResultResize.Visibility = drawer ? Visibility.Visible : Visibility.Collapsed;

            SimpleCompactNavigation.Visibility = workbench && narrow ? Visibility.Visible : Visibility.Collapsed;
            SimpleTabCanvasButton.IsChecked = narrow && _narrowPanel is null && !resultsVisible;
            SimpleTabDockButton.IsChecked = narrow && _narrowPanel == "simple";

            var hasPlayback = _session.CanPlay || _session.IsBatchMode;
            if (!hasPlayback) _simplePlaybackOpen = false;
            SimplePlaybackToggle.Visibility = workbench && hasPlayback ? Visibility.Visible : Visibility.Collapsed;
            SimplePlaybackToggle.IsChecked = _simplePlaybackOpen;
            PlaybackBar.Visibility = hasPlayback && _simplePlaybackOpen ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            SimpleWorkbenchDock.Visibility = Visibility.Collapsed;
            SimpleCompactNavigation.Visibility = Visibility.Collapsed;
            SimplePlaybackToggle.Visibility = Visibility.Collapsed;
            PlaybackBar.Visibility = Visibility.Visible;

            var activeInspector = _inspectionPanelOverride switch { "left" => "Contours", "right" => "Parameters", _ => view.ActiveInspector };
            var leftVisible = workbench && !external && (narrow ? _narrowPanel == "left"
                : compact ? activeInspector == "Contours" && (view.LeftPanelOpen || _inspectionPanelOverride == "left") : view.LeftPanelOpen || _inspectionPanelOverride == "left");
            var rightVisible = workbench && !external && (narrow ? _narrowPanel == "right"
                : compact ? activeInspector == "Parameters" && (view.RightPanelOpen || _inspectionPanelOverride == "right") : view.RightPanelOpen || _inspectionPanelOverride == "right");
            var resultsVisible = workbench && _showResults && (!narrow || _narrowPanel == "results");
            var resultsOnly = resultsVisible && (_resultsExpanded || narrow);
            var leftWidth = leftVisible ? Math.Clamp(view.LeftWidth, 240, 400) : 0;
            var rightWidth = rightVisible ? Math.Clamp(view.RightWidth, 320, 480) : 0;
            var sidebarBudget = Math.Max(0, width - 32 - 520);
            var minimumLeft = leftVisible ? 240 : 0;
            var minimumRight = rightVisible ? 320 : 0;
            var extra = leftWidth + rightWidth - minimumLeft - minimumRight;
            if (!narrow && leftWidth + rightWidth > sidebarBudget && extra > 0)
            {
                var fraction = Math.Clamp((sidebarBudget - minimumLeft - minimumRight) / extra, 0, 1);
                leftWidth = minimumLeft + (leftWidth - minimumLeft) * fraction;
                rightWidth = minimumRight + (rightWidth - minimumRight) * fraction;
            }
            if (external && resultsVisible && !resultsOnly)
                rightWidth = Math.Min(_session.Store.NcReviewWidth, Math.Max(0, WorkArea.ActualWidth - 376));

            LeftPanel.Visibility = leftVisible ? Visibility.Visible : Visibility.Collapsed;
            RightPanel.Visibility = rightVisible ? Visibility.Visible : Visibility.Collapsed;
            ReviewPanel.Visibility = resultsVisible ? Visibility.Visible : Visibility.Collapsed;
            LeftColumn.Width = leftVisible ? narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(leftWidth) : new GridLength(0);
            RightColumn.Width = rightWidth > 0 ? narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(rightWidth) : new GridLength(0);
            CanvasColumn.Width = narrow && (leftVisible || rightVisible) ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            CanvasPanel.Visibility = !workbench || resultsOnly || narrow && (leftVisible || rightVisible) ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetRowSpan(CanvasPanel, external ? 4 : 1);
            Grid.SetColumn(ReviewPanel, external && !resultsOnly ? 2 : 1);
            Grid.SetRow(ReviewPanel, external || resultsOnly ? 0 : 2);
            Grid.SetRowSpan(ReviewPanel, external || resultsOnly ? 4 : 1);
            var drawer = resultsVisible && !external && !resultsOnly;
            MainViewRow.Height = new GridLength(drawer ? 1 - view.ResultHeightRatio : 1, GridUnitType.Star);
            ResultsRow.Height = drawer ? new GridLength(view.ResultHeightRatio, GridUnitType.Star) : new GridLength(0);
            var stripVisible = workbench && advanced && !external && !resultsVisible && !(narrow && leftVisible) && !(narrow && rightVisible);
            ResultStrip.Visibility = stripVisible ? Visibility.Visible : Visibility.Collapsed;
            ResultStripRow.Height = new GridLength(stripVisible ? 36 : 0);
            ResultResize.Visibility = drawer ? Visibility.Visible : Visibility.Collapsed;
            LeftResize.Visibility = leftVisible && !narrow ? Visibility.Visible : Visibility.Collapsed;
            RightResize.Visibility = rightVisible && !narrow ? Visibility.Visible : Visibility.Collapsed;
            NcResize.Visibility = external && resultsVisible && !resultsOnly ? Visibility.Visible : Visibility.Collapsed;
            // The resize handle is declared before the result panel but remains above it for input.
            Canvas.SetZIndex(NcResize, 2);
            CompactNavigation.Visibility = workbench && narrow ? Visibility.Visible : Visibility.Collapsed;
            PreviewPanelButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
            PreviewPanelButton.IsChecked = narrow && _narrowPanel is null;
            ContoursPanelButton.IsChecked = narrow && _narrowPanel == "left";
            ParametersPanelButton.IsChecked = narrow && _narrowPanel == "right";
            ResultsPanelButton.IsChecked = narrow && resultsVisible;
            ShowLeftButton.Visibility = workbench && !external && !narrow && CanvasPanel.Visibility == Visibility.Visible && !leftVisible ? Visibility.Visible : Visibility.Collapsed;
            ShowRightButton.Visibility = workbench && !external && !narrow && CanvasPanel.Visibility == Visibility.Visible && !rightVisible ? Visibility.Visible : Visibility.Collapsed;
            ShowNcDetailsButton.Visibility = workbench && !advanced && external && !narrow && !resultsVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        ExpandResultsButton.Content = _resultsExpanded ? "返回预览" : "大视图";
        ExpandResultsButton.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        CloseResultsButton.Content = external ? "查看预览" : "收起";
        SourceToggle.Visibility = FinishedToggle.Visibility = SourceLegend.Visibility = FinishedLegend.Visibility = external ? Visibility.Collapsed : Visibility.Visible;
        SourceToggle.IsChecked = view.ShowSource; FinishedToggle.IsChecked = view.ShowFinished;
        RapidToggle.IsChecked = view.ShowRapid; ToolpathToggle.IsChecked = view.ShowToolpaths; DirectionsToggle.IsChecked = view.ShowDirections;
        SourceLegend.IsChecked = view.ShowSource; FinishedLegend.IsChecked = view.ShowFinished;
        RapidLegend.IsChecked = view.ShowRapid; ToolpathLegend.IsChecked = view.ShowToolpaths; DirectionsLegend.IsChecked = view.ShowDirections;
        Preview.ShowSource = view.ShowSource; Preview.ShowFinished = view.ShowFinished; Preview.ShowRapid = view.ShowRapid;
        Preview.ShowDirections = view.ShowDirections; Preview.ShowToolpaths = view.ShowToolpaths;
        QueueDefaultSceneFit();
    }

    private void RefreshWorkbenchPresentation()
    {
        var stale = _session.HasStalePlan && !_session.IsNcDocument;
        Preview.IsPlanStale = stale;
        StalePlanBadge.Visibility = stale ? Visibility.Visible : Visibility.Collapsed;
        CanvasLegend.Visibility = _session.Document is not null || _session.IsNcDocument ? Visibility.Visible : Visibility.Collapsed;
        var returnedFromOrder = _showToolpathOrder && !_session.CanExport;
        if (returnedFromOrder) { _showToolpathOrder = false; Refilter(); }
        ContourOrderToggle.IsEnabled = _session.CanExport;
        ContourOrderToggle.IsChecked = _showToolpathOrder;
        ContourAllToggle.IsChecked = !_showToolpathOrder;
        ToolTipService.SetToolTip(ContourOrderToggle, _session.CanExport ? "查看本次有效刀路的加工顺序" : "生成有效刀路后查看加工顺序");
        if (returnedFromOrder) ContourCount.Text = "刀路待更新 │ 已返回全部轮廓";
        DiagnosticShortcut.Content = $"诊断 {_diagnosticGroups.Count}";
        RefreshContourSelection();
        SetPreviewFocus();
        var config = _session.Config;
        if (!HasReusableConfigurationErrors)
        {
            var depths = NcGenerator.DepthPasses(config);
            var layers = depths.Count;
            var list = depths.Count <= 8 ? $"\n层位 Z：{string.Join("、", depths.Select(z => z.ToString("0.###")))}" : "";
            var passText = layers > 1
                ? config.Machining.LeaveSkin > 0 ? $"留皮 {config.Machining.LeaveSkin:0.###} mm │ {layers} 遍" : $"分层 {layers} 遍"
                : "单次最终深度";
            DepthSummary.Text = $"切入 {config.SurfaceZ - config.Machining.CuttingDepth:0.###} mm │ {passText} │ 安全 Z 高出板面 {config.Machining.SafeZ - config.SurfaceZ:0.###} mm" + list;
            SafeDepthLabel.Text = $"安全 Z {config.Machining.SafeZ:0.###} mm";
            SurfaceDepthLabel.Text = $"板面 Z {config.SurfaceZ:0.###} mm";
            TargetDepthLabel.Text = $"目标 Z {config.Machining.CuttingDepth:0.###} mm";
        }
        else
        {
            DepthSummary.Text = "请先修正参数，再计算加工层数";
            SafeDepthLabel.Text = "安全 Z —"; SurfaceDepthLabel.Text = "板面 Z —"; TargetDepthLabel.Text = "目标 Z —";
        }
        RefreshSimpleDock();
    }

    private void RefreshSimpleDock()
    {
        if (SimpleHeroActionButton is null) return;
        var doc = _session.Document;
        var includedCount = _session.Contours.Count(c => c.IsIncluded);
        var totalCount = _session.Contours.Count;
        SimpleFileHeading.Text = doc is null ? "等待打开图纸" : _session.FileName;
        ToolTipService.SetToolTip(SimpleFileHeading, _session.SourcePath);
        SimpleContourSummary.Text = doc is null
            ? "打开 DWG / DXF 后自动识别加工轮廓"
            : $"加工 {includedCount} / {totalCount} 轮廓 │ 点击画布轮廓可直接编辑";
        SimpleContourToggleBtn.Visibility = doc is not null && totalCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        SimpleContourPickerHost.Visibility = doc is not null && totalCount > 0 && _simpleContoursExpanded ? Visibility.Visible : Visibility.Collapsed;
        SimpleContourToggleArrow.Text = _simpleContoursExpanded ? "▴" : "▾";
        SimpleChangeFileButton.IsEnabled = !ConfigurationActionBlocked;

        var c = _session.Config;
        var profileShort = c.Machine.Profile == MachineProfile.LncRouter ? "宝元 LNC" : "通用 Fanuc";
        var skinPart = c.Machining.LeaveSkin > 0 ? $" │ 留皮 {c.Machining.LeaveSkin:0.###}mm" : "";
        SimpleParamDigest.Text = $"{profileShort} │ 板厚 {c.Machining.BoardThickness:0.###}mm │ 目标 Z{c.Machining.CuttingDepth:0.###}mm │ Ø{c.Tool.Diameter:0.###}mm{skinPart}";

        var multiBoard = doc is not null && ToolpathPlanner.FindSheetCandidates(doc).Count > 1;
        var errors = _session.ValidationErrors;
        var advancedTarget = ResolveSimpleAlertAdvancedTarget(multiBoard);
        if (errors.Count > 0)
        {
            var first = errors.First();
            var label = FieldNames.GetValueOrDefault(first.Key, first.Key);
            var message = errors.Count == 1
                ? $"{label}：{first.Value}"
                : $"{errors.Count} 项参数待修正 │ {label}：{first.Value}";
            SimpleAlertText.Text = message;
            ToolTipService.SetToolTip(SimpleAlertText, message);
            var hasConfirmWarnings = _session.Diagnostics.Any(d => d.RequiresConfirmation);
            var remedy = ResolveValidationRemedy(first.Key, hasConfirmWarnings);
            SimpleAlertRemedyText.Text = remedy ?? "";
            SimpleAlertRemedyText.Visibility = string.IsNullOrWhiteSpace(remedy) ? Visibility.Collapsed : Visibility.Visible;
            var isCoreField = IsSimpleCoreField(first.Key);
            if (isCoreField)
            {
                SimpleAlertActionButton.Content = "修正";
                SimpleAlertActionButton.Visibility = Visibility.Visible;
            }
            else if (_diagnosticGroups.Count > 0)
            {
                SimpleAlertActionButton.Content = "查看详情";
                SimpleAlertActionButton.Visibility = Visibility.Visible;
            }
            else
            {
                SimpleAlertActionButton.Visibility = Visibility.Collapsed;
            }
            SimpleAlertAdvancedButton.Visibility = advancedTarget is not null ? Visibility.Visible : Visibility.Collapsed;
            SimpleAlertAdvancedButton.IsEnabled = !ConfigurationActionBlocked;
            ApplySimpleAlertAccent(isError: true);
            SimpleAlertBanner.Visibility = Visibility.Visible;
        }
        else if (_diagnosticGroups.Count > 0 || _session.Diagnostics.Count > 0)
        {
            var ui = BuildWorkbenchUiState();
            var primary = SelectPrimarySimpleDiagnostic();
            if (primary is not null)
            {
                var headline = FormatSimpleAlertHeadline(primary);
                var badge = string.IsNullOrWhiteSpace(ui.DiagnosticBadgeText) ? "诊断提示" : ui.DiagnosticBadgeText;
                var prefix = primary.Severity == DiagnosticSeverity.Error
                    ? badge
                    : primary.RequiresConfirmation ? $"{badge}（需核对）" : badge;
                SimpleAlertText.Text = $"{prefix} │ {headline}";
                ToolTipService.SetToolTip(SimpleAlertText, primary.Message);
                var remedy = ResolveSimpleAlertRemedy(primary)
                    ?? _session.Diagnostics
                        .Where(d => d.Severity == primary.Severity && !string.IsNullOrWhiteSpace(d.Remedy))
                        .Select(d => d.Remedy!.Trim())
                        .FirstOrDefault();
                SimpleAlertRemedyText.Text = remedy ?? "";
                SimpleAlertRemedyText.Visibility = string.IsNullOrWhiteSpace(remedy) ? Visibility.Collapsed : Visibility.Visible;
                ApplySimpleAlertAccent(isError: primary.Severity == DiagnosticSeverity.Error || _session.GenerationOutcome == GenerationOutcome.Failed);
            }
            else
            {
                SimpleAlertText.Text = $"{ui.DiagnosticBadgeText} │ {_diagnosticGroups[0].Summary}";
                ToolTipService.SetToolTip(SimpleAlertText, _diagnosticGroups[0].Details);
                SimpleAlertRemedyText.Text = "";
                SimpleAlertRemedyText.Visibility = Visibility.Collapsed;
                ApplySimpleAlertAccent(isError: _session.GenerationOutcome == GenerationOutcome.Failed || ui.HighestDiagnosticSeverity == DiagnosticSeverity.Error);
            }
            SimpleAlertActionButton.Content = "查看详情";
            SimpleAlertActionButton.Visibility = Visibility.Visible;
            SimpleAlertAdvancedButton.Visibility = advancedTarget is not null ? Visibility.Visible : Visibility.Collapsed;
            SimpleAlertAdvancedButton.IsEnabled = !ConfigurationActionBlocked;
            SimpleAlertBanner.Visibility = Visibility.Visible;
        }
        else
        {
            SimpleAlertRemedyText.Text = "";
            SimpleAlertRemedyText.Visibility = Visibility.Collapsed;
            SimpleAlertAdvancedButton.Visibility = Visibility.Collapsed;
            SimpleAlertBanner.Visibility = Visibility.Collapsed;
        }
        SimpleResultStatusText.Text = _session.IsBusy
            ? "正在处理中，请稍候…"
            : doc is null ? "打开图纸后一键生成刀路"
            : errors.Count > 0 ? $"{errors.Count} 项参数有误，请修正"
            : includedCount == 0 ? "请至少勾选 1 个参与加工的轮廓"
            : _session.HasStalePlan ? "参数或轮廓已变化 │ 请重新生成刀路"
            : _session.CanExport && _session.IsBatchMode && _session.BatchResult is { } batch
                ? $"多母板已就绪 │ {batch.Programs.Length} 块母板 │ 可直接导出"
            : _session.CanExport && _session.Plan is { } plan
                ? $"刀路已就绪 │ {plan.Toolpaths.Length} 条路线 │ 可直接导出"
            : _session.GenerationOutcome == GenerationOutcome.Failed ? "生成失败 │ 请查看诊断提示"
            : $"已就绪 │ 准备生成 {includedCount} 个轮廓的刀路";

        if (_session.IsBusy)
        {
            SimpleHeroActionButton.Content = "取消计算";
            SimpleHeroActionButton.IsEnabled = true;
        }
        else if (_session.IsNcDocument)
        {
            SimpleHeroActionButton.Content = _session.Playback.IsPlaying ? "暂停模拟" : "播放模拟";
            SimpleHeroActionButton.IsEnabled = _session.CanPlay;
        }
        else if (doc is null)
        {
            SimpleHeroActionButton.Content = "打开图纸 (DWG / DXF / NC)";
            SimpleHeroActionButton.IsEnabled = !ConfigurationActionBlocked;
        }
        else if (_session.CanExport && !_session.HasStalePlan)
        {
            SimpleHeroActionButton.Content = multiBoard ? "导出多个 NC" : "导出 NC 程序";
            SimpleHeroActionButton.IsEnabled = !ConfigurationActionBlocked;
        }
        else
        {
            SimpleHeroActionButton.Content = _session.HasStalePlan ? "重新生成刀路 (F5)" : "生成刀路 (F5)";
            SimpleHeroActionButton.IsEnabled = _session.CanGenerate && !ConfigurationActionBlocked;
        }

        var showRegen = doc is not null && !_session.IsBusy && _session.CanExport && !_session.HasStalePlan;
        SimpleRegenerateButton.Visibility = showRegen ? Visibility.Visible : Visibility.Collapsed;
        SimpleRegenColumn.Width = showRegen ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        SimpleRegenerateButton.IsEnabled = _session.CanGenerate && !ConfigurationActionBlocked;
        SimplePrintLabelButton.IsEnabled = CanPrintLabels;
        var canPreviewResults = _session.IsNcDocument || _session.Plan is not null || _session.IsBatchMode || _diagnosticGroups.Count > 0;
        SimplePreviewNcButton.IsEnabled = canPreviewResults;
        SimplePreviewNcButton.Content = _showResults ? "收起结果" : "查看结果 / NC";
    }

    private void RefreshContourSelection()
    {
        if (SelectedContourHeading is null || _refiltering) return;
        var selected = ContourList.SelectedItems.OfType<ContourRow>().ToArray();
        ContourSelectionSummary.Text = $"选中 {selected.Length} │ 加工 {_session.Contours.Count(c => c.IsIncluded)} / {_session.Contours.Count}";
        IncludeVisibleMenu.Text = $"加工当前显示的 {_filteredContours.Count} 个轮廓";
        ExcludeVisibleMenu.Text = $"不加工当前显示的 {_filteredContours.Count} 个轮廓";
        IncludeVisibleMenu.IsEnabled = ExcludeVisibleMenu.IsEnabled = _filteredContours.Count > 0;
        OutsideSelectedMenu.Text = $"选中 {selected.Length} 项设为外侧零件";
        InsideSelectedMenu.Text = $"选中 {selected.Length} 项设为内侧孔";
        OutsideSelectedMenu.IsEnabled = InsideSelectedMenu.IsEnabled = SelectedOutsideButton.IsEnabled = SelectedInsideButton.IsEnabled = selected.Length > 0;
        ContourSelectionDetails.Visibility = selected.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedContourHeading.Text = selected.Length == 1 ? $"选中轮廓 │ {selected[0].Id}" : $"选中 {selected.Length} 个轮廓";
        var outside = selected.Length > 0 && selected.All(c => c.Side == CutSide.Outside);
        var inside = selected.Length > 0 && selected.All(c => c.Side == CutSide.Inside);
        SelectedOutsideButton.IsChecked = outside; SelectedInsideButton.IsChecked = inside;
        SelectedSideSummary.Text = outside ? "外侧：保留轮廓内的零件" : inside ? "内侧：加工孔的内部" : "混合加工侧 │ 选择一侧批量应用";
        SelectedSideDiagram.Visibility = outside || inside ? Visibility.Visible : Visibility.Collapsed;
        if (outside || inside) SelectedSideDiagram.Side = inside ? CutSide.Inside : CutSide.Outside;

        if (SimpleSelectedContourCard is null) return;
        SimpleSelectedContourCard.Visibility = selected.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (selected.Length > 0)
        {
            if (selected.Length == 1)
            {
                SimpleSelectedThumb.Visibility = Visibility.Visible;
                SimpleSelectedThumb.Contour = selected[0].Contour;
                SimpleSelectedHeading.Text = $"{selected[0].Id} │ {selected[0].SizeText}";
                SimpleSelectedSubtext.Text = selected[0].IsOuterCandidate
                    ? $"{selected[0].Layer} │ 识别为母板边框"
                    : $"图层 {selected[0].Layer}";
            }
            else
            {
                SimpleSelectedThumb.Visibility = Visibility.Collapsed;
                SimpleSelectedHeading.Text = $"已选中 {selected.Length} 个轮廓";
                SimpleSelectedSubtext.Text = $"其中 {selected.Count(c => c.IsIncluded)} 个参与加工";
            }
            var allIncluded = selected.All(c => c.IsIncluded);
            var noneIncluded = selected.All(c => !c.IsIncluded);
            SimpleIncludeSelectedCheck.IsChecked = allIncluded ? true : noneIncluded ? false : null;
            var editable = !ConfigurationActionBlocked && !_session.IsNcDocument;
            SimpleIncludeSelectedCheck.IsEnabled = editable;
            SimpleOutsideButton.IsChecked = outside;
            SimpleInsideButton.IsChecked = inside;
            SimpleOutsideButton.IsEnabled = SimpleInsideButton.IsEnabled = editable;
        }
    }

    private void ContourMode_Click(object sender, RoutedEventArgs e)
    {
        _showToolpathOrder = ReferenceEquals(sender, ContourOrderToggle) && _session.CanExport;
        ContourOrderToggle.IsChecked = _showToolpathOrder; ContourAllToggle.IsChecked = !_showToolpathOrder;
        Refilter();
    }

    private void FocusSelectionOnCanvas()
    {
        _resultsExpanded = false;
        _narrowPanel = null;
        ApplyView();
        DispatcherQueue.TryEnqueue(() => { Preview.UpdateLayout(); Preview.FitToSelection(); });
    }

    private void Legend_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing || sender is not ToggleButton { Tag: string layer } button) return;
        var enabled = button.IsChecked == true;
        var view = _session.CurrentView;
        _session.CurrentView = layer switch
        {
            "Source" => view with { ShowSource = enabled }, "Finished" => view with { ShowFinished = enabled },
            "Toolpath" => view with { ShowToolpaths = enabled }, "Rapid" => view with { ShowRapid = enabled },
            "Directions" => view with { ShowDirections = enabled }, _ => view
        };
    }

    private void ResultShortcut_Click(object sender, RoutedEventArgs e)
    {
        _showResults = true;
        SelectResultRoute(((sender as FrameworkElement)?.Tag as string) switch
        {
            "Code" => WorkbenchResultRoute.Code, "Diagnostics" => WorkbenchResultRoute.Diagnostics, _ => WorkbenchResultRoute.Summary
        });
        if (Root.ActualWidth < 900) _narrowPanel = "results";
        ApplyView();
    }

    private void BatchBoard_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not BatchNcProgram program) return;
        if (!_session.IsBatchMode || _session.HasStalePlan)
        {
            ShowNotice("刀路已过期", "设置已变化，请重新生成刀路后再切换母板预览。", InfoBarSeverity.Warning);
            return;
        }
        _session.SelectBatchProgram(program.SheetContourId);
        _showResults = true;
        SelectResultRoute(WorkbenchResultRoute.Code);
        if (Root.ActualWidth < 900) _narrowPanel = "results";
        ApplyView();
        SetPreviewFocus();
    }

    private void ClearBatchBoard_Click(object sender, RoutedEventArgs e)
    {
        _session.SelectBatchProgram(null);
        SetPreviewFocus();
        ApplyView();
    }

    private void SetPreviewFocus()
    {
        var ids = ContourList.SelectedItems.OfType<ContourRow>().Select(row => row.Id);
        if (_session.SelectedBatchProgram is { } selected)
            ids = ids.Concat([selected.SheetContourId]).Concat(
                selected.Plan.Toolpaths.Select(path => $"{selected.SheetContourId}:{path.ContourId}"));
        Preview.SetFocused(ids.Distinct(StringComparer.Ordinal));
    }

    private void ExpandResults_Click(object sender, RoutedEventArgs e)
    {
        _resultsExpanded = !_resultsExpanded;
        _showResults = true;
        ApplyView();
    }

    private void NcResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_session.IsNcDocument || Root.ActualWidth < 900) return;
        if (_ncWidthBeforeDrag == 0)
        {
            _ncWidthBeforeDrag = _session.Store.NcReviewWidth;
            _session.Store.NcReviewWidth = RightColumn.ActualWidth;
        }
        _session.Store.NcReviewWidth -= e.HorizontalChange;
        ApplyView();
    }

    private void NcResize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_ncWidthBeforeDrag == 0) return;
        if (e.Canceled)
        {
            _session.Store.NcReviewWidth = _ncWidthBeforeDrag;
            _ncWidthBeforeDrag = 0;
            ApplyView();
            return;
        }
        try { _session.Store.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _session.Store.NcReviewWidth = _ncWidthBeforeDrag;
            ShowNotice("阅读布局未保存", error.Message, InfoBarSeverity.Warning);
            ApplyView();
        }
        finally { _ncWidthBeforeDrag = 0; }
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
            "ToolType" => ToolTypeBox, "SpindleDirection" => SpindleDirectionBox, "CutDirection" => CutDirectionBox,
            "Profile" => MachineProfileBox, "ZReference" => ZReferenceBox, "OriginMode" => OriginModeBox,
            "SheetContourId" => SheetContourBox, "ManualOrigin" => ManualOriginXBox,
            "EntryMode" => EntryModeBox, "ToolChange" => ToolChangeBox,
            _ => _numberBoxes.GetValueOrDefault(field)
        };
        return control is null ? null : (group, control);
    }

    private void FocusParameter(string field)
    {
        if (IsSimpleMode)
        {
            if (_simpleNumberBoxes.TryGetValue(field, out var simpleBox))
            {
                DispatcherQueue.TryEnqueue(() => { simpleBox.StartBringIntoView(); simpleBox.Focus(FocusState.Programmatic); });
                return;
            }
            if (field == "Profile")
            {
                DispatcherQueue.TryEnqueue(() => { SimpleMachineProfileBox.StartBringIntoView(); SimpleMachineProfileBox.Focus(FocusState.Programmatic); });
                return;
            }
            return;
        }
        if (ParameterTarget(field) is not { } target) return;
        if (target.Group is not null) target.Group.IsExpanded = true;
        if (field is "RampLength" or "RampFeed") RampParametersPanel.Visibility = Visibility.Visible;
        if (field is "ParkX" or "ParkY" or "ParkZ") ParkingParametersPanel.Visibility = Visibility.Visible;
        if (field is "ManualOrigin" or "ManualOriginX" or "ManualOriginY") ManualOriginPanel.Visibility = Visibility.Visible;
        var focusControl = field == "SheetContourId" && SheetContourBox.Visibility != Visibility.Visible
            ? (OriginModeBox.IsEnabled ? (FrameworkElement)OriginModeBox : MachineParametersExpander)
            : target.Control;
        DispatcherQueue.TryEnqueue(() => { focusControl.StartBringIntoView(); focusControl.Focus(FocusState.Programmatic); });
    }

    private void PresentFirstValidationError(IReadOnlyDictionary<string, string> errors)
    {
        var field = errors.Keys.FirstOrDefault();
        if (field is null) { _presentedValidationField = null; return; }
        if (field == _presentedValidationField) return;
        _presentedValidationField = field;
        FocusParameter(field);
    }

    private void LocateDiagnosticSource_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DiagnosticGroup { SourceLineIndices.Length: > 0 } diagnostic) return;
        SelectResultRoute(WorkbenchResultRoute.Code);
        var line = diagnostic.SourceLineIndices[0];
        if (line < 0 || line >= NcList.Items.Count) return;
        var row = NcList.Items[line];
        NcList.SelectedItems.Clear(); NcList.SelectedItems.Add(row);
        NcList.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
        NcList.Focus(FocusState.Programmatic);
    }
}
