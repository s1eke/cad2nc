using System.Collections.Immutable;
using System.Globalization;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using NetTopologySuite.Geometries;

namespace Cad2Nc.Tests.ViewModels;

public sealed class WorkbenchViewModelTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "cad2nc-vm-tests-" + Guid.NewGuid().ToString("N"));

    public WorkbenchViewModelTests() => Directory.CreateDirectory(directory);

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private string PathFor(string name) => Path.Combine(directory, name);

    private static Contour Rectangle(string id, string layer, double x, double y, double w, double h, bool outer = false) =>
        new(id, layer, new GeometryFactory().CreatePolygon([
            new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h), new(x, y)
        ]), outer);

    private CadDocument SingleBoardDocument(params Diagnostic[] diagnostics) => new(
        PathFor("panel.dxf"),
        "vm-single-hash",
        [
            Rectangle("SHEET", "母板", 0, 0, 500, 500, outer: true),
            Rectangle("P1", "零件", 20, 20, 120, 80),
            Rectangle("P2", "开槽", 200, 40, 80, 60)
        ],
        [.. diagnostics]);

    private (WorkbenchViewModel Vm, WorkbenchSession Session, UserStore Store) CreateVm(CadDocument? document = null)
    {
        var store = new UserStore(PathFor("settings"));
        var doc = document ?? SingleBoardDocument();
        var session = new WorkbenchSession(store, new FakeImporter(doc));
        var vm = new WorkbenchViewModel(session);
        return (vm, session, store);
    }

    [Fact]
    public async Task LargeDocumentPublishesSnapshotsAndKeepsViewportChangesLocal()
    {
        var doc = SingleBoardDocument() with
        {
            Contours = [.. Enumerable.Range(0, 2000).Select(i => Rectangle($"P{i}", "parts", i * 10, 0, 5, 5))]
        };
        var (vm, session, _) = CreateVm(doc);
        using var disposeSession = session;
        using var disposeVm = vm;
        int adds = 0, resets = 0, changes = 0, layouts = 0, focus = 0;
        vm.FilteredContours.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
            else adds++;
        };
        vm.SelectedContourIds.CollectionChanged += (_, _) => focus++;
        vm.PropertyChanged += (_, _) => changes++;
        session.LayoutChanged += (_, _) => layouts++;
        await session.LoadCadAsync(doc.SourcePath);
        Assert.Equal(2000, vm.FilteredContours.Count);
        Assert.Equal(0, adds);
        Assert.Equal(1, resets);
        vm.SetSelectedContours(session.Contours.Select(r => r.Id));
        Assert.Equal(1, focus);
        var selection = session.CurrentSelection;
        changes = 0;
        session.Contours[0].IsIncluded = false;
        Assert.True(selection["P0"].Included);
        Assert.False(session.CurrentSelection["P0"].Included);
        Assert.Equal(1999, vm.IncludedContourCount);
        Assert.Equal(1, resets);
        Assert.InRange(changes, 1, 200);
        changes = 0;
        for (var x = 0; x < 60; x++) session.CurrentView = session.CurrentView with { HasViewport = true, CenterX = x };
        Assert.Equal(0, changes);
        Assert.Equal(0, layouts);
        session.CurrentView = session.CurrentView with { LeftWidth = 300 };
        Assert.Equal(1, layouts);
        session.Undo();
        Assert.True(session.CurrentSelection["P0"].Included);
        Assert.Equal(2000, vm.IncludedContourCount);
    }

    [Fact]
    public async Task AmbiguousDraftStopsGeneratedOutputAndSurvivesModeSwitch()
    {
        var (vm, session, _) = CreateVm();
        using var disposeSession = session;
        using var disposeVm = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));
        await session.GenerateAsync();
        Assert.True(session.CanExport);
        var previous = session.Config;
        Assert.False(vm.TryCommitParameterText("CuttingDepth", "-0,1", CultureInfo.GetCultureInfo("zh-CN")));
        vm.ToggleModeCommand.Execute(null);
        Assert.Equal(previous, session.Config);
        Assert.Equal("-0,1", vm.FormatParameterText("CuttingDepth"));
        Assert.False(session.CanExport || session.CanPlay || session.CanCopy || session.CanGenerate);
        Assert.True(vm.TryCommitParameterText("CuttingDepth", "-0.1", CultureInfo.GetCultureInfo("zh-CN")));
        Assert.False(vm.HasPendingDraft("CuttingDepth"));
        Assert.True(session.CanGenerate);
        Assert.False(session.CanExport);
    }

    [Fact]
    public async Task FilterIsVisibleAcrossModesAndPartsOnlyIsOneUndoStep()
    {
        var (vm, session, _) = CreateVm();
        using var disposeSession = session;
        using var disposeVm = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));
        vm.SetAdvancedModeCommand.Execute(true);
        vm.ContourSearchText = "P1";
        vm.SetAdvancedModeCommand.Execute(false);
        Assert.True(vm.HasContourFilter);
        Assert.Contains("P1", vm.ContourFilterText);
        Assert.Single(vm.FilteredContours);
        vm.ExcludeVisibleContoursCommand.Execute(null);
        Assert.True(session.Contours.Single(c => c.Id == "P2").IsIncluded);
        vm.ClearContourFiltersCommand.Execute(null);
        Assert.False(vm.HasContourFilter);
        Assert.Equal(3, vm.FilteredContours.Count);
        session.SetIncluded(["SHEET"], true);
        var revision = session.Revision;
        var initial = session.Contours.Select(c => c.IsIncluded).ToArray();
        vm.IncludeVisiblePartsOnlyCommand.Execute(null);
        Assert.Equal(revision + 1, session.Revision);
        Assert.Equal([false, true, true], session.Contours.Select(c => c.IsIncluded));
        vm.IncludeVisiblePartsOnlyCommand.Execute(null);
        Assert.Equal(revision + 1, session.Revision);
        session.Undo();
        Assert.Equal(initial, session.Contours.Select(c => c.IsIncluded));
    }

    [Fact]
    public async Task SimpleAndAdvancedModesShareSingleParameterTruthAndLocaleFallback()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));

        Assert.True(vm.IsSimpleMode);
        Assert.False(vm.IsAdvancedMode);
        Assert.Equal("简单模式", vm.ModeIndicatorText);

        var german = CultureInfo.GetCultureInfo("de-DE");
        Assert.True(vm.TryCommitParameterText(nameof(MachiningConfig.BoardThickness), "18.5", german));
        Assert.True(vm.TryCommitParameterText(nameof(MachiningConfig.LeaveSkin), "0,46", german));
        Assert.True(vm.TryCommitParameterText(nameof(ToolConfig.Diameter), "8.0", german));

        Assert.Equal(18.5, session.Config.Machining.BoardThickness);
        Assert.Equal(0.5, session.Config.Machining.LeaveSkin);
        Assert.Equal(8.0, session.Config.Tool.Diameter);

        // Switching to Advanced Mode preserves exact values without drift.
        vm.ToggleModeCommand.Execute(null);
        Assert.True(vm.IsAdvancedMode);
        Assert.Equal("高级模式", vm.ModeIndicatorText);
        Assert.Equal("18.5", vm.FormatParameterText(nameof(MachiningConfig.BoardThickness)));
        Assert.Equal("0.5", vm.FormatParameterText(nameof(MachiningConfig.LeaveSkin)));
        Assert.Equal("8", vm.FormatParameterText(nameof(ToolConfig.Diameter)));

        // Editing in Advanced Mode updates the same backing config visible in Simple Mode.
        Assert.True(vm.TryCommitParameterText(nameof(MachiningConfig.CuttingDepth), "-0.25", german));
        vm.ToggleModeCommand.Execute(null);
        Assert.True(vm.IsSimpleMode);
        Assert.Equal(-0.25, vm.Config.Machining.CuttingDepth);
        Assert.Equal("-0.25", vm.FormatParameterText(nameof(MachiningConfig.CuttingDepth)));
    }

    [Fact]
    public async Task MachineProfileSwitchResetsPendingDraftsAndEmitsStructuredNotice()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));

        // Enter invalid draft text first.
        Assert.False(vm.TryCommitParameterText(nameof(ToolConfig.Diameter), "not-a-number"));
        Assert.True(vm.HasPendingDraft(nameof(ToolConfig.Diameter)));
        Assert.Equal("not-a-number", vm.FormatParameterText(nameof(ToolConfig.Diameter)));
        Assert.NotNull(vm.GetFieldError(nameof(ToolConfig.Diameter)));
        Assert.False(vm.GenerateCommand.CanExecute(null));

        // Switching machine profile must cleanly reset pending draft & validation errors.
        vm.SwitchMachineProfileCommand.Execute(MachineProfile.LegacyFanuc);

        Assert.Equal(MachineProfile.LegacyFanuc, vm.MachineProfile);
        Assert.False(vm.HasPendingDraft(nameof(ToolConfig.Diameter)));
        Assert.Null(vm.GetFieldError(nameof(ToolConfig.Diameter)));
        Assert.Empty(vm.ValidationErrors);
        Assert.NotNull(vm.CurrentNotice);
        Assert.Equal(NoticeSeverity.Success, vm.CurrentNotice!.Severity);
        Assert.Equal("机床内置参数已应用", vm.CurrentNotice.Title);
        Assert.Equal("就绪", vm.StatusBarText);
        Assert.True(vm.GenerateCommand.CanExecute(null));

        vm.DismissNoticeCommand.Execute(null);
        Assert.Null(vm.CurrentNotice);
        Assert.Equal("就绪", vm.StatusBarText);
    }

    [Fact]
    public async Task InteractionGateLocksCommandsAndParameterMutations()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));
        vm.SetSelectedContours(["P1"]);
        vm.TryCommitParameterText(nameof(ToolConfig.Diameter), "8");
        Assert.True(vm.UndoCommand.CanExecute(null));
        Assert.True(vm.ToggleModeCommand.CanExecute(null));
        Assert.True(vm.IncludeSelectedContoursCommand.CanExecute(null));
        Assert.True(vm.GenerateCommand.CanExecute(null));

        using (var modalLease = vm.Gate.TryEnter(UiInteractionScope.ModalDialog))
        {
            Assert.NotNull(modalLease);
            Assert.False(vm.AreParametersEnabled);
            Assert.False(vm.UndoCommand.CanExecute(null));
            Assert.False(vm.ToggleModeCommand.CanExecute(null));
            Assert.False(vm.SwitchMachineProfileCommand.CanExecute(MachineProfile.LegacyFanuc));
            Assert.False(vm.IncludeSelectedContoursCommand.CanExecute(null));
            Assert.False(vm.GenerateCommand.CanExecute(null));
            Assert.False(vm.TryCommitParameterText(nameof(ToolConfig.Diameter), "10"));
            Assert.Equal(8, session.Config.Tool.Diameter);
        }

        Assert.True(vm.AreParametersEnabled);
        Assert.True(vm.UndoCommand.CanExecute(null));
        Assert.True(vm.GenerateCommand.CanExecute(null));
    }

    [Fact]
    public async Task DirtyTrackingUsesStructuralSnapshotsAndUndoRestoresCleanState()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;
        var sourcePath = PathFor("panel.dxf");
        File.WriteAllText(sourcePath, "fixture");
        await session.LoadCadAsync(sourcePath);

        Assert.True(vm.IsDirty);
        Assert.Contains("未保存", vm.DocumentTitle);

        var taskPath = PathFor("panel.cad2nc.json");
        await session.SaveTaskAsync(taskPath);
        Assert.False(vm.IsDirty);
        Assert.DoesNotContain("未保存", vm.DocumentTitle);

        // ToolNumber with FollowToolOffset updates both T and H in one undo step.
        Assert.True(vm.FollowToolOffset);
        Assert.True(vm.TryCommitParameterText(nameof(ToolConfig.ToolNumber), "5"));
        Assert.Equal(5, session.Config.Tool.ToolNumber);
        Assert.Equal(5, session.Config.Tool.LengthOffset);
        Assert.True(vm.IsDirty);

        vm.UndoCommand.Execute(null);
        Assert.False(vm.IsDirty);
        Assert.Equal(2, session.Config.Tool.ToolNumber);
        Assert.Equal(2, session.Config.Tool.LengthOffset);
    }

    [Fact]
    public async Task ContourFilteringAndSelectionCommandsOperateCleanly()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));

        Assert.Equal(3, vm.FilteredContours.Count);
        Assert.Contains("母板", vm.AvailableLayers);
        Assert.Contains("零件", vm.AvailableLayers);
        Assert.Contains("开槽", vm.AvailableLayers);

        vm.SelectedLayerFilter = "开槽";
        Assert.Single(vm.FilteredContours);
        Assert.Equal("P2", vm.FilteredContours[0].Id);

        vm.SelectedLayerFilter = WorkbenchViewModel.AllLayersLabel;
        vm.ContourSearchText = "P1";
        Assert.Single(vm.FilteredContours);
        Assert.Equal("P1", vm.FilteredContours[0].Id);

        vm.ContourSearchText = "";
        vm.SetSelectedContours(["P1", "P2"]);
        Assert.True(vm.HasSelectedContours);

        vm.SetSelectedCutSideCommand.Execute(CutSide.Inside);
        Assert.Equal(CutSide.Inside, session.Contours.Single(c => c.Id == "P1").Side);
        Assert.Equal(CutSide.Inside, session.Contours.Single(c => c.Id == "P2").Side);

        vm.ExcludeSelectedContoursCommand.Execute(null);
        Assert.Equal(0, vm.IncludedContourCount);

        vm.ToggleIncludeSelectedContoursCommand.Execute(null);
        Assert.Equal(2, vm.IncludedContourCount);
    }

    [Fact]
    public async Task SimpleAlertRecoveryRoutesCoreErrorLocallyAndAdvancedErrorsToAdvancedMode()
    {
        // 1. Simple core field error stays in Simple Mode and focuses the field.
        var (vm1, session1, _) = CreateVm();
        using (session1)
        using (vm1)
        {
            await session1.LoadCadAsync(PathFor("panel.dxf"));
            vm1.TryCommitParameterText(nameof(ToolConfig.Diameter), "-2");
            Assert.True(vm1.SimpleAlert.IsVisible);
            Assert.False(vm1.SimpleAlert.ShowAdvancedAction);

            SimpleAlertRecoveryTarget? received = null;
            vm1.RecoveryNavigationRequested += (_, args) => received = args.Target;
            vm1.HandleSimpleAlertPrimaryActionCommand.Execute(null);

            Assert.True(vm1.IsSimpleMode);
            Assert.Equal(nameof(ToolConfig.Diameter), vm1.FocusRequestedField);
            Assert.NotNull(received);
            Assert.Equal(nameof(ToolConfig.Diameter), received!.Field);
        }

        // 2. Advanced parameter error routes to Advanced Mode Parameters panel.
        var (vm2, session2, _) = CreateVm();
        using (session2)
        using (vm2)
        {
            await session2.LoadCadAsync(PathFor("panel.dxf"));
            vm2.TryCommitParameterText(nameof(MachiningConfig.SafeZ), "0");
            Assert.True(vm2.SimpleAlert.IsVisible);
            Assert.True(vm2.SimpleAlert.ShowAdvancedAction);

            SimpleAlertRecoveryTarget? received = null;
            vm2.RecoveryNavigationRequested += (_, args) => received = args.Target;
            vm2.RecoverSimpleAlertToAdvancedCommand.Execute(null);

            Assert.True(vm2.IsAdvancedMode);
            Assert.Equal("Parameters", session2.CurrentView.ActiveInspector);
            Assert.True(session2.CurrentView.RightPanelOpen);
            Assert.Equal(nameof(MachiningConfig.SafeZ), vm2.FocusRequestedField);
            Assert.NotNull(received);
            Assert.False(received!.OpenContoursPanel);
        }

        // 3. CutSide diagnostic routes to Advanced Mode Contours panel and selects offending contours.
        var diagnosticDoc = SingleBoardDocument(new Diagnostic(
            "nested_outside", "嵌套外轮廓请核对", DiagnosticSeverity.Warning,
            RelatedField: "CutSide", RelatedContourIds: ["P2"], RequiresConfirmation: true));
        var (vm3, session3, _) = CreateVm(diagnosticDoc);
        using (session3)
        using (vm3)
        {
            await session3.LoadCadAsync(PathFor("panel.dxf"));
            vm3.ContourSearchText = "P1"; // Active filter should be cleared on recovery.
            Assert.True(vm3.SimpleAlert.IsVisible);
            Assert.True(vm3.SimpleAlert.ShowAdvancedAction);

            vm3.RecoverSimpleAlertToAdvancedCommand.Execute(null);

            Assert.True(vm3.IsAdvancedMode);
            Assert.Equal("Contours", session3.CurrentView.ActiveInspector);
            Assert.True(session3.CurrentView.LeftPanelOpen);
            Assert.Equal("", vm3.ContourSearchText);
            Assert.Equal(["P2"], vm3.SelectedContourIds.ToArray());
        }
    }

    [Fact]
    public async Task GeneratePlaybackNavigationResultsDrawerAndSettingsWorkEndToEnd()
    {
        var (vm, session, store) = CreateVm();
        using var _ = session;
        using var __ = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));

        // Navigation & Results drawer
        vm.NavigateCommand.Execute(AppPage.Guide);
        Assert.Equal(AppPage.Guide, vm.ActivePage);
        Assert.Equal(9, vm.GuideCards.Count);

        vm.NavigateCommand.Execute(AppPage.Settings);
        Assert.Equal(AppPage.Settings, vm.ActivePage);
        vm.Theme = "Dark";
        Assert.Equal("Dark", store.Theme);
        vm.SaveStartupConfigCommand.Execute(null);
        Assert.Equal(session.Config, store.StartupConfig);

        vm.NavigateCommand.Execute(AppPage.Workbench);
        await vm.GenerateCommand.ExecuteAsync(null);

        Assert.Equal(WorkbenchPhase.ReadyToSave, vm.UiState.Phase);
        Assert.True(vm.CanExport);
        Assert.True(vm.PlaybackState.CanPlay);
        Assert.False(vm.PlaybackState.IsPlaying);

        vm.TogglePlaybackCommand.Execute(null);
        Assert.True(vm.PlaybackState.IsPlaying);
        vm.SetPlaybackSpeedCommand.Execute(4.0);
        Assert.Equal(4.0, vm.PlaybackState.Speed);
        vm.ResetPlaybackCommand.Execute(null);
        Assert.False(vm.PlaybackState.IsPlaying);
        Assert.Equal(0, vm.PlaybackState.PositionSeconds);

        vm.ToggleResultsDrawerCommand.Execute(null);
        Assert.True(vm.IsResultsDrawerOpen);
        Assert.Equal(WorkbenchResultRoute.Code, vm.ActiveResultRoute);
        vm.CloseResultsDrawerCommand.Execute(null);
        Assert.False(vm.IsResultsDrawerOpen);
    }

    [Fact]
    public async Task ContourRowEditabilityTracksInteractionGateAndVisibleBulkCommandsWork()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));

        Assert.All(session.Contours, row => Assert.True(row.IsEditable));

        using (var lease = vm.Gate.TryEnter(UiInteractionScope.FilePicker))
        {
            Assert.NotNull(lease);
            Assert.False(vm.CanEditContours);
            Assert.All(session.Contours, row => Assert.False(row.IsEditable));
            Assert.False(vm.IncludeVisibleContoursCommand.CanExecute(null));
            Assert.False(vm.ExcludeVisibleContoursCommand.CanExecute(null));
            Assert.False(vm.IncludeVisiblePartsOnlyCommand.CanExecute(null));
        }

        Assert.All(session.Contours, row => Assert.True(row.IsEditable));
        vm.IncludeVisibleContoursCommand.Execute(null);
        Assert.Equal(3, vm.IncludedContourCount);

        vm.IncludeVisiblePartsOnlyCommand.Execute(null);
        Assert.Equal(2, vm.IncludedContourCount);
        Assert.False(session.Contours.Single(c => c.Id == "SHEET").IsIncluded);

        vm.ExcludeVisibleContoursCommand.Execute(null);
        Assert.Equal(0, vm.IncludedContourCount);
    }

    [Fact]
    public async Task GuideCardsAreBuiltLazilyOnlyWhenGuidePageIsActive()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));

        Assert.Equal(AppPage.Workbench, vm.ActivePage);
        Assert.Empty(vm.GuideCards);

        vm.TryCommitParameterText(nameof(ToolConfig.Diameter), "8");
        Assert.Empty(vm.GuideCards);

        vm.NavigateCommand.Execute(AppPage.Guide);
        Assert.Equal(9, vm.GuideCards.Count);
        Assert.Contains("刀径 8 mm", vm.GuideCards[1].CurrentValue);
    }

    [Fact]
    public async Task ToolpathOrderModeAndSelectionProjectionsStayConsistent()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;
        await session.LoadCadAsync(PathFor("panel.dxf"));
        await vm.GenerateCommand.ExecuteAsync(null);

        Assert.True(vm.CanShowToolpathOrder);
        vm.ShowToolpathOrder = true;
        Assert.Equal(2, vm.FilteredContours.Count);
        Assert.All(vm.FilteredContours, row => Assert.False(string.IsNullOrEmpty(row.ToolpathOrderText)));

        vm.SetSelectedContours(["P1", "P2"]);
        Assert.Equal(true, vm.SelectedIncludedCheckState);
        Assert.True(vm.AreSelectedOutside);

        session.SetIncluded(["P2"], false);
        Assert.Null(vm.SelectedIncludedCheckState);
        // Editing invalidated the plan, so toolpath order mode resets automatically.
        Assert.False(vm.ShowToolpathOrder);
        Assert.Equal(3, vm.FilteredContours.Count);
    }

    [Fact]
    public void RepeatedIdenticalShowNoticeAssignsDistinctIdAndRaisesPropertyChanged()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;

        var noticeChanges = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(WorkbenchViewModel.CurrentNotice))
                noticeChanges++;
        };

        vm.ShowNotice("任务已保存", "panel.cad2nc.json · C:\\work", NoticeSeverity.Success, "打开文件夹", "dir:C:\\work", toolTip: "C:\\work\\panel.cad2nc.json");
        var first = vm.CurrentNotice;

        vm.ShowNotice("任务已保存", "panel.cad2nc.json · C:\\work", NoticeSeverity.Success, "打开文件夹", "dir:C:\\work", toolTip: "C:\\work\\panel.cad2nc.json");
        var second = vm.CurrentNotice;

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.True(first!.Id > 0);
        Assert.True(second!.Id > first.Id);
        Assert.NotEqual(first, second);
        Assert.Equal("C:\\work\\panel.cad2nc.json", second.ToolTip);
        Assert.Equal(2, noticeChanges);
    }

    [Fact]
    public void StatusBarTextDoesNotMirrorCurrentNotice()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;

        var statusBarChanges = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(WorkbenchViewModel.StatusBarText))
                statusBarChanges++;
        };

        Assert.Equal("就绪", vm.StatusBarText);

        vm.ShowNotice("NC 已导出", "panel.nc · C:\\nc", NoticeSeverity.Success, "打开文件夹", "dir:C:\\nc", toolTip: "C:\\nc\\panel.nc");
        Assert.NotNull(vm.CurrentNotice);
        Assert.Equal("就绪", vm.StatusBarText);

        vm.ShowNotice("导出失败", "磁盘已满", NoticeSeverity.Error);
        Assert.Equal("就绪", vm.StatusBarText);

        vm.DismissNoticeCommand.Execute(null);
        Assert.Null(vm.CurrentNotice);
        Assert.Equal("就绪", vm.StatusBarText);
        Assert.Equal(0, statusBarChanges);
    }

    [Fact]
    public void ShowNoticeOnSettingsPageSyncsErrorAndWarningAndClearsOnSuccess()
    {
        var (vm, session, _) = CreateVm();
        using var _ = session;
        using var __ = vm;

        // Notices on Workbench page must not mutate SettingsErrorText.
        Assert.Equal(AppPage.Workbench, vm.ActivePage);
        vm.ShowNotice("导出失败", "无法写入文件", NoticeSeverity.Error);
        Assert.Equal("", vm.SettingsErrorText);
        Assert.False(vm.HasSettingsError);

        vm.NavigateCommand.Execute(AppPage.Settings);

        vm.ShowNotice("主题偏好未保存", "设置文件被占用", NoticeSeverity.Warning);
        Assert.Equal("设置文件被占用", vm.SettingsErrorText);
        Assert.True(vm.HasSettingsError);

        vm.ShowNotice("启动默认未保存", "拒绝访问", NoticeSeverity.Error);
        Assert.Equal("拒绝访问", vm.SettingsErrorText);
        Assert.True(vm.HasSettingsError);

        vm.ShowNotice("提示", "普通提示不清空错误", NoticeSeverity.Info);
        Assert.Equal("拒绝访问", vm.SettingsErrorText);
        Assert.True(vm.HasSettingsError);

        vm.ShowNotice("启动默认已保存", "后续新建会话将使用当前加工参数。", NoticeSeverity.Success);
        Assert.Equal("", vm.SettingsErrorText);
        Assert.False(vm.HasSettingsError);
    }

    private sealed class FakeImporter(CadDocument document) : ICadImporter
    {
        public Task<CadImportResult> LoadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CadImportResult(document));
    }
}
