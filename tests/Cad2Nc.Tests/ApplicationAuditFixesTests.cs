using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Types.Units;
using Cad2Nc.Application;
using Cad2Nc.Core;
using NetTopologySuite.Geometries;
using DwgDocument = ACadSharp.CadDocument;

namespace Cad2Nc.Tests;

public sealed class ApplicationAuditFixesTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "cad2nc-app-audit-" + Guid.NewGuid().ToString("N"));
    private string SettingsDirectory => Path.Combine(directory, "settings");
    private string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    public ApplicationAuditFixesTests() => Directory.CreateDirectory(directory);

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private string PathFor(string name) => Path.Combine(directory, name);

    private static Contour Rectangle(string id, double x, double y, double w, double h, bool sheet = false) =>
        new(id, sheet ? "母板" : "零件", new GeometryFactory().CreatePolygon([
            new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h), new(x, y)
        ]), sheet);

    private CadDocument SingleBoardDocument() => new(PathFor("single.dxf"), "single-hash",
        [Rectangle("S1", 0, 0, 120, 100, sheet: true), Rectangle("P1", 10, 10, 30, 30)], []);

    private CadDocument MultiBoardDocument() => new(PathFor("multi.dxf"), "multi-hash",
        [
            Rectangle("C10", 200, 0, 100, 100, sheet: true),
            Rectangle("B", 210, 10, 20, 20),
            Rectangle("C2", 0, 0, 100, 100, sheet: true),
            Rectangle("A", 10, 10, 20, 20)
        ], []);

    private sealed class FakeImporter(CadDocument document) : ICadImporter
    {
        public Task<CadImportResult> LoadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CadImportResult(document));
    }

    // 1. Persistence & ParameterConfigurationStorage fixes

    [Fact]
    public void OutdatedPresetMissingFieldDoesNotWipeOtherSettingsOrPresets()
    {
        var store = new UserStore(SettingsDirectory);
        var validConfig = ConfigurationDefaults.Lnc() with
        {
            Machining = ConfigurationDefaults.Lnc().Machining with { CuttingFeed = 8800 }
        };
        store.Theme = "Dark";
        store.LastConfig = validConfig;
        store.UpdateTaskDirectory(PathFor("tasks"));
        store.UpdateNcDirectory(PathFor("nc"));
        store.TouchRecent(PathFor("recent.cad2nc.json"));
        store.SavePreset("保留配置", validConfig);
        store.SavePreset("旧版配置", validConfig);
        store.SavePreset("损坏配置", validConfig);

        var data = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        data["presets"]![1]!["config"]!["machining"]!.AsObject().Remove("prioritizePartStability");
        data["presets"]![2]!["config"]!["tool"]!["diameter"] = -5;
        File.WriteAllText(SettingsPath, data.ToJsonString());

        var reopened = new UserStore(SettingsDirectory);
        Assert.NotNull(reopened.LoadWarning);
        Assert.Equal("Dark", reopened.Theme);
        Assert.Equal(validConfig, reopened.LastConfig);
        Assert.Equal(PathFor("tasks"), reopened.TaskDirectory);
        Assert.Equal(PathFor("nc"), reopened.NcDirectory);
        Assert.Contains(PathFor("recent.cad2nc.json"), reopened.RecentTasks);
        Assert.Contains(reopened.Presets, p => p.Name == "保留配置");
        Assert.Contains(reopened.Presets, p => p.Name == "旧版配置" && p.Config.Machining.PrioritizePartStability);
        Assert.DoesNotContain(reopened.Presets, p => p.Name == "损坏配置");
    }

    [Fact]
    public void OuterSettingsFallbackResetsThemeAndInvalidLastConfigSavesLncDefaults()
    {
        var store = new UserStore(SettingsDirectory);
        store.Theme = "Dark";
        store.LastConfig = ConfigurationDefaults.Lnc() with
        {
            Tool = ConfigurationDefaults.Lnc().Tool with { Diameter = -5 }
        };
        store.Save();

        var savedJson = JsonNode.Parse(File.ReadAllText(SettingsPath))!;
        Assert.Equal("LncRouter", savedJson["lastConfig"]!["machine"]!["profile"]!.GetValue<string>());

        var corrupted = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        corrupted["schemaVersion"] = 999;
        File.WriteAllText(SettingsPath, corrupted.ToJsonString());

        var fallback = new UserStore(SettingsDirectory);
        Assert.NotNull(fallback.LoadWarning);
        Assert.Equal("Default", fallback.Theme);
        Assert.Null(fallback.TaskDirectoryOverride);
        Assert.Null(fallback.NcDirectoryOverride);
    }

    [Fact]
    public void EarlierLoadWarningIsNotOverwrittenByLaterDirectoryWarning()
    {
        var store = new UserStore(SettingsDirectory);
        store.Save();
        var data = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        data["lastConfig"]!["tool"]!["diameter"] = -1;
        data["taskDirectory"] = "relative-path";
        File.WriteAllText(SettingsPath, data.ToJsonString());

        var reopened = new UserStore(SettingsDirectory);
        Assert.NotNull(reopened.LoadWarning);
        Assert.Contains("上次使用的参数无效", reopened.LoadWarning);
    }

    [Fact]
    public void TaskStorageRejectsWhitespaceContourIdsAndInvalidResolveSourcePaths()
    {
        var document = SingleBoardDocument();
        var taskPath = PathFor("whitespace-contour.cad2nc.json");
        TaskStorage.Save(taskPath, document, ConfigurationDefaults.Lnc(), document.DefaultSelection, new(),
            new WorkpieceSetup { SheetContourId = "S1" });

        var json = JsonNode.Parse(File.ReadAllText(taskPath))!.AsObject();
        json["contours"]![0]!["id"] = "   ";
        File.WriteAllText(taskPath, json.ToJsonString());
        Assert.Throws<InvalidDataException>(() => TaskStorage.Read(taskPath));

        var validTask = new TaskFile(TaskStorage.SchemaVersion, @"\\evil-server\share\board.dxf", "h",
            ConfigurationDefaults.Lnc(), [], new ViewState(), new WorkpieceSetup());
        Assert.Throws<InvalidDataException>(() => TaskStorage.ResolveSource(taskPath, validTask));

        var nonCadTask = validTask with { SourcePath = "script.exe" };
        Assert.Throws<InvalidDataException>(() => TaskStorage.ResolveSource(taskPath, nonCadTask));

        var localTask = validTask with { SourcePath = "board.dxf" };
        Assert.Throws<ArgumentException>(() => TaskStorage.ResolveSource(Path.GetPathRoot(directory)!, localTask));
    }

    [Fact]
    public void PublicApiNullAndInvalidPathGuardsThrowExpectedExceptions()
    {
        Assert.ThrowsAny<ArgumentException>(() => TaskStorage.Read(""));
        Assert.ThrowsAny<ArgumentException>(() => ParameterConfigurationStorage.Read("   "));
        Assert.Throws<ArgumentException>(() => ParameterConfigurationStorage.NormalizePath(PathFor(".")));
        Assert.Throws<ArgumentException>(() => ParameterConfigurationStorage.NormalizePath(PathFor("..")));
        Assert.Throws<ArgumentException>(() => ParameterConfigurationStorage.NormalizePath(PathFor(ParameterConfigurationStorage.Extension)));
        Assert.ThrowsAny<ArgumentException>(() => new UserStore(SettingsDirectory).TouchRecent("  "));
        Assert.Throws<ArgumentNullException>(() => FileOpenRequest.FromPaths(null!));
        Assert.Throws<ArgumentNullException>(() => new FileOpenGate().Admit(null!));
        Assert.Throws<ArgumentNullException>(() => WorkbenchUiState.Create(null!, 0, 0, null));
        Assert.Throws<ArgumentNullException>(() => CommandLine.IsRequested(null!));

        using var session = new WorkbenchSession(new UserStore(SettingsDirectory));
        Assert.Throws<ArgumentNullException>(() => session.ApplyPreset(null!));
        Assert.Throws<ArgumentNullException>(() => session.CurrentView = null!);
    }

    // 2. WorkbenchSession, Inspection, WorkbenchUiState, NcPlaybackController fixes

    [Fact]
    public async Task MultiBoardPreservesBatchResultAsStaleAndGuardsSingleExport()
    {
        var document = MultiBoardDocument();
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory), new FakeImporter(document));
        await session.LoadCadAsync(document.SourcePath);
        await session.GenerateAsync();

        Assert.True(session.IsBatchMode);
        Assert.True(session.CanExport);
        Assert.False(session.HasStalePlan);
        Assert.Contains(session.InspectionItems, item => item.Id == "auto.plan" && item.Status == InspectionStatus.Passed);
        Assert.Contains(session.InspectionItems, item => item.Id == "review.origin" && item.Summary.Contains("多母板"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExportNcAsync(PathFor("single.nc")));

        session.UpdateConfig(session.Config with { Machining = session.Config.Machining with { CuttingFeed = 7200 } });
        Assert.NotNull(session.BatchResult);
        Assert.True(session.IsBatchMode);
        Assert.True(session.HasStalePlan);
        Assert.False(session.CanExport);
        Assert.Throws<InvalidOperationException>(() => session.SelectBatchProgram("C2"));

        var ui = WorkbenchUiState.Create(session, 0, 0, null);
        Assert.Equal(WorkbenchPhase.Stale, ui.Phase);
        Assert.Equal("更新刀路", ui.GenerateLabel);
    }

    [Fact]
    public async Task MultiBoardWithManualOriginCanSaveTaskCleanly()
    {
        var document = MultiBoardDocument();
        File.WriteAllText(document.SourcePath, "fixture");
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory), new FakeImporter(document));
        await session.LoadCadAsync(document.SourcePath);
        session.UpdateConfig(session.Config with { OriginMode = OriginMode.Manual });

        Assert.True(session.CanSaveTask);
        var taskPath = PathFor("multi-manual.cad2nc.json");
        await session.SaveTaskAsync(taskPath);
        var reloaded = TaskStorage.Read(taskPath);
        Assert.Equal(OriginMode.SheetLowerLeft, reloaded.Config.OriginMode);
    }

    [Fact]
    public async Task MultiBoardAllEmptyBoardsEmitsClearErrorMessage()
    {
        var document = new CadDocument(PathFor("empty-boards.dxf"), "empty-boards",
            [
                Rectangle("S1", 0, 0, 100, 100, sheet: true),
                Rectangle("S2", 200, 0, 100, 100, sheet: true)
            ], []);
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory), new FakeImporter(document));
        await session.LoadCadAsync(document.SourcePath);
        session.SetIncluded(["S1"], true);

        var error = await Assert.ThrowsAsync<ToolpathGenerationException>(() => session.GenerateAsync());
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.Contains(session.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && !string.IsNullOrWhiteSpace(d.Message));
    }

    [Fact]
    public async Task SupersededGenerationFailureDoesNotCorruptNewerRevision()
    {
        var document = SingleBoardDocument();
        var pending = new TaskCompletionSource<ToolpathPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory), new FakeImporter(document),
            planner: (_, _) => pending.Task);
        await session.LoadCadAsync(document.SourcePath);

        var running = session.GenerateAsync();
        session.UpdateConfig(session.Config with { Machining = session.Config.Machining with { CuttingFeed = 7500 } });
        Assert.Equal(GenerationOutcome.Superseded, session.GenerationOutcome);

        pending.SetException(new ToolpathGenerationException("旧版本失败"));
        await running;

        Assert.Equal(GenerationOutcome.Superseded, session.GenerationOutcome);
        Assert.DoesNotContain(session.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task UpdateWorkpieceClearsManualOriginErrorsAndUpdateConfigRejectsNonFiniteDoubles()
    {
        var document = SingleBoardDocument();
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory), new FakeImporter(document));
        await session.LoadCadAsync(document.SourcePath);
        session.UpdateConfig(session.Config with { OriginMode = OriginMode.Manual });
        session.UpdateManualOriginCoordinate("ManualOriginX", 100);
        Assert.True(session.ValidationErrors.ContainsKey("ManualOriginX"));

        session.UpdateWorkpiece(new WorkpieceSetup { ManualOrigin = new Point2(100, 200) });
        Assert.False(session.ValidationErrors.ContainsKey("ManualOriginX"));
        Assert.False(session.ValidationErrors.ContainsKey("ManualOriginY"));
        Assert.False(session.TryGetRejectedNumber("ManualOriginX", out _));

        Assert.Throws<ArgumentException>(() => session.UpdateConfig(session.Config with
        {
            Machining = session.Config.Machining with { CuttingFeed = double.NaN }
        }));
        Assert.Throws<ArgumentException>(() => session.UpdateConfig(session.Config with
        {
            Tool = session.Config.Tool with { Diameter = double.PositiveInfinity }
        }));
    }

    [Fact]
    public void UndoStackIsCappedAndDisposedSessionRejectsMutations()
    {
        var session = new WorkbenchSession(new UserStore(SettingsDirectory));
        for (var i = 1; i <= 125; i++)
        {
            session.UpdateConfig(session.Config with
            {
                Machining = session.Config.Machining with { CuttingFeed = 5000 + i }
            });
        }
        var undoSteps = 0;
        while (session.CanUndo)
        {
            session.Undo();
            undoSteps++;
        }
        Assert.Equal(100, undoSteps);

        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.UpdateConfig(ConfigurationDefaults.Lnc()));
        Assert.Throws<ObjectDisposedException>(() => session.Undo());
        Assert.Throws<ObjectDisposedException>(() => session.CurrentView = new ViewState());
    }

    [Fact]
    public async Task LoadingFromNcModeReportsLoadingPhaseAndNcInspectionAvoidsCadPrompts()
    {
        var ncPath = PathFor("sample.nc");
        File.WriteAllText(ncPath, "%\nO0001\nG21 G17 G90 G94\nG00 X0 Y0 Z5\nG01 Z-1 F200\nG01 X10 F600\nM30\n%\n");
        var pending = new TaskCompletionSource<CadImportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory),
            new DelegateImporter((_, _) => pending.Task));

        await session.LoadNcAsync(ncPath);
        Assert.True(session.IsNcDocument);
        Assert.DoesNotContain(session.InspectionItems, item => item.Id == "auto.document");
        Assert.Contains(session.InspectionItems, item => item.Id == "auto.nc_document");

        var opening = session.LoadCadAsync("next.dxf");
        Assert.True(session.IsBusy);
        var state = WorkbenchUiState.Create(session, 0, 0, null);
        Assert.Equal(WorkbenchPhase.Loading, state.Phase);

        pending.SetResult(new CadImportResult(SingleBoardDocument()));
        await opening;
        Assert.False(session.IsNcDocument);
    }

    [Fact]
    public void InspectionMapsControllerFieldsAndPlaybackSeekToEndPausesCleanly()
    {
        var item = new InspectionItem("diag.park", "停车", "s", "d", InspectionKind.Guidance,
            InspectionScope.Generation, InspectionStatus.Information, false, false, false,
            "ParkZ", [], "", 0, null);
        Assert.Equal("review.controller", item.GroupId);

        var controller = new NcPlaybackController();
        controller.Load(NcPlaybackParser.Parse("G21 G17 G90 G94\nG00 X0 Y0 Z5\nG01 Z-1 F60\nG01 X10 F300\nM30\n"));
        controller.Play();
        Assert.True(controller.IsPlaying);
        controller.Seek(0.5);
        Assert.True(controller.IsPlaying);
        controller.Seek(1.0);
        Assert.False(controller.IsPlaying);
        Assert.Equal(1.0, controller.Progress);
    }

    // 3. CommandLine fixes

    [Fact]
    public async Task CommandLineRecognizesFlagsRejectsHelpAsOptionValueAndValidatesManualOriginUpfront()
    {
        Assert.True(CommandLine.IsRequested(["--split-boards"]));
        Assert.True(CommandLine.IsRequested(["--output", "out.nc"]));
        Assert.True(CommandLine.IsRequested(["--profile", "lnc"]));
        Assert.False(CommandLine.IsRequested([PathFor("drawing.dxf")]));

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitHelpAsValue = await CommandLine.RunAsync(["--convert", "--help"], output, error);
        Assert.Equal(1, exitHelpAsValue);
        Assert.Empty(output.ToString());

        output.GetStringBuilder().Clear(); error.GetStringBuilder().Clear();
        var exitShortHelpAsValue = await CommandLine.RunAsync(["--convert", "a.dxf", "--output", "b.nc", "--profile", "-h"], output, error);
        Assert.Equal(1, exitShortHelpAsValue);
        Assert.Empty(output.ToString());

        output.GetStringBuilder().Clear(); error.GetStringBuilder().Clear();
        var exitConvertShortHelp = await CommandLine.RunAsync(["--convert", "-h", "--output", "b.nc"], output, error);
        Assert.Equal(1, exitConvertShortHelp);
        Assert.Contains("Missing or duplicate value: --convert", error.ToString());
        Assert.Empty(output.ToString());

        output.GetStringBuilder().Clear(); error.GetStringBuilder().Clear();
        var exitNegativeOriginParsesValue = await CommandLine.RunAsync(
            ["--convert", PathFor("missing-neg.dxf"), "--output", PathFor("neg.nc"), "--origin", "manual", "--origin-x", "-10.5", "--origin-y", "-20.25"], output, error);
        Assert.Equal(1, exitNegativeOriginParsesValue);
        Assert.DoesNotContain("Missing or duplicate value", error.ToString());

        output.GetStringBuilder().Clear(); error.GetStringBuilder().Clear();
        var exitMissingManualCoords = await CommandLine.RunAsync(
            ["--convert", PathFor("does-not-exist.dxf"), "--output", PathFor("out.nc"), "--origin", "manual"], output, error);
        Assert.Equal(1, exitMissingManualCoords);
        Assert.Contains("--origin-x", error.ToString());
    }

    [Fact]
    public async Task CommandLineReportsDynamicACadSharpVersion()
    {
        var drawing = new DwgDocument();
        drawing.Header.InsUnits = UnitsType.Millimeters;
        var rect = new LwPolyline { IsClosed = true };
        rect.Vertices.AddRange([new(0, 0), new(100, 0), new(100, 80), new(0, 80)]);
        drawing.Entities.Add(rect);
        var source = PathFor("cli-version.dxf");
        using (var writer = new DxfWriter(source, drawing, false)) writer.Write();
        var target = PathFor("cli-version.nc");

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await CommandLine.RunAsync(["--convert", source, "--output", target, "--profile", "legacy"], output, error);
        Assert.Equal(0, exit);
        using var payload = JsonDocument.Parse(output.ToString());
        var expected = typeof(DwgDocument).Assembly.GetName().Version!.ToString(3);
        Assert.Equal($"ACadSharp {expected}", payload.RootElement.GetProperty("importer").GetString());
    }

    // 4. SavePaths, BoardLabels, FileOpenRequest fixes

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".nc")]
    [InlineData("CON")]
    [InlineData("CON.nc")]
    [InlineData("nul.nc")]
    [InlineData("COM1.nc")]
    [InlineData("LPT9")]
    [InlineData("bad*name.nc")]
    [InlineData("bad:name.nc")]
    [InlineData("trailing ")]
    [InlineData("trailing.")]
    public void SavePathsRejectsDotReservedIllegalAndExtensionOnlyNcNames(string badName)
    {
        Assert.Throws<ArgumentException>(() => SavePaths.NormalizeNcPath(PathFor(badName)));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".cad2nc.json")]
    [InlineData("CON.cad2nc.json")]
    [InlineData("bad<name.cad2nc.json")]
    [InlineData("trailing ")]
    public void SavePathsRejectsInvalidTaskNamesAndWhitespaceCurrentTaskPath(string badName)
    {
        Assert.Throws<ArgumentException>(() => SavePaths.NormalizeTaskPath(PathFor(badName)));
        Assert.Throws<ArgumentException>(() => SavePaths.TaskPath(PathFor("board.dwg"), directory, "   "));
    }

    [Fact]
    public void BoardLabelsNaturalOrderStockClassificationAndOriginModeAreAccurate()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var document = MultiBoardDocument();
            var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc());
            var when = new DateTimeOffset(2026, 9, 13, 12, 34, 56, TimeSpan.Zero);
            var labels = BoardLabelBuilder.BuildBatch(document, result, printedAtUtc: when);

            Assert.Equal(["C2", "C10"], labels.Labels.Select(l => l.BoardId));
            Assert.Equal(["01/02", "02/02"], labels.Labels.Select(l => l.Sequence));
            using var qr = JsonDocument.Parse(labels.Labels[0].QrPayload);
            Assert.Equal("2026-09-13T12:34:56.0000000+00:00", qr.RootElement.GetProperty("printedAtUtc").GetString());
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        // Included outer candidate (not active sheet) must count as machined part, not stock,
        // and stale SheetContourId must be ignored when OriginMode != SheetLowerLeft.
        var singleDoc = new CadDocument(PathFor("outer-part.dxf"), "outer-hash",
            [
                Rectangle("S1", 0, 0, 100, 100, sheet: true),
                Rectangle("P1", 200, 0, 40, 40, sheet: true)
            ], []);
        var manualConfig = ConfigurationDefaults.Lnc() with { OriginMode = OriginMode.Manual };
        var selection = singleDoc.DefaultSelection.SetItem("P1", new ContourSelection(true, CutSide.Outside));
        var plan = ToolpathPlanner.Generate(new PlanningRequest(singleDoc, manualConfig, selection,
            Workpiece: new WorkpieceSetup { SheetContourId = "S1", ManualOrigin = new Point2(0, 0) }));
        var singleLabel = Assert.Single(BoardLabelBuilder.BuildSingle(singleDoc, plan).Labels);

        Assert.Equal("单板", singleLabel.BoardId);
        Assert.Equal(1, singleLabel.PartCount);
        var p1Path = Assert.Single(singleLabel.Paths, p => p.Id == "P1");
        Assert.True(p1Path.IsHighlighted);
        Assert.False(p1Path.IsStock);
    }

    [Fact]
    public void FileOpenRequestDistinguishesTaskJsonFromConfigJson()
    {
        var taskPath = PathFor("job.cad2nc.json");
        var configPath = PathFor("preset.cad2nc.config.json");
        var plainJson = PathFor("random.json");
        File.WriteAllText(taskPath, "{}");
        File.WriteAllText(configPath, "{}");
        File.WriteAllText(plainJson, "{}");

        var taskRequest = FileOpenRequest.FromPaths([taskPath], allowTask: true);
        Assert.True(taskRequest.IsValid);
        Assert.True(taskRequest.IsTask);

        var configRequest = FileOpenRequest.FromPaths([configPath], allowTask: true);
        Assert.False(configRequest.IsValid);
        Assert.Contains("参数配置文件", configRequest.Error);

        var plainRequest = FileOpenRequest.FromPaths([plainJson], allowTask: true);
        Assert.False(plainRequest.IsValid);
    }

    [Fact]
    public async Task GenerateBatchAsyncMaintainsSessionStateConsistencyAndClearsStaleSingleNc()
    {
        var document = MultiBoardDocument();
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory), new FakeImporter(document));
        await session.LoadCadAsync(document.SourcePath);

        var batch = await session.GenerateBatchAsync();

        Assert.True(batch.Succeeded);
        Assert.Same(batch, session.BatchResult);
        Assert.True(session.IsBatchMode);
        Assert.Null(session.Plan);
        Assert.Equal(GenerationOutcome.Succeeded, session.GenerationOutcome);
        Assert.True(session.CanExport);
        Assert.False(session.HasStalePlan);
        Assert.Equal(2, session.SheetCandidates.Count);
    }

    [Fact]
    public async Task BatchReviewIsBoundToOneSuccessfulGenerationEvenWithUnchangedInputs()
    {
        var document = MultiBoardDocument();
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory), new FakeImporter(document));
        await session.LoadCadAsync(document.SourcePath);
        var first = await session.GenerateBatchAsync();
        var folder = Path.Combine(SettingsDirectory, "新建 目录");
        var manifest = new BatchExportManifest(folder, first);
        await session.GenerateAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExportReviewedBatchAsync(manifest));
        Assert.False(Directory.Exists(folder));
        var current = new BatchExportManifest(folder, session.BatchResult!);
        session.SelectBatchProgram(current.Targets[1].SheetId);
        Assert.Equal(2, (await session.ExportReviewedBatchAsync(current)).Length);
        session.Contours.First(row => row.IsIncluded).IsIncluded = false;
        Assert.Contains("加工轮廓", session.DescribeStalePlan());
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExportReviewedBatchAsync(current));
    }

    [Fact]
    public async Task CachedValidationErrorsAndNcCodeStayConsistentAcrossEdits()
    {
        var document = SingleBoardDocument();
        using var session = new WorkbenchSession(new UserStore(SettingsDirectory), new FakeImporter(document));
        await session.LoadCadAsync(document.SourcePath);

        var errorsFirst = session.ValidationErrors;
        var errorsSecond = session.ValidationErrors;
        Assert.Same(errorsFirst, errorsSecond);
        Assert.Empty(errorsFirst);

        await session.GenerateAsync();
        var ncFirst = session.NcCode;
        var ncSecond = session.NcCode;
        Assert.Same(ncFirst, ncSecond);
        Assert.NotEmpty(ncFirst);

        session.SetInputError("Diameter", "无效");
        var errorsAfter = session.ValidationErrors;
        Assert.NotSame(errorsFirst, errorsAfter);
        Assert.True(errorsAfter.ContainsKey("Diameter"));
        Assert.Empty(session.NcCode);
    }

    [Fact]
    public void UndoHistoryBoundsDepthAndTracksStructuralDirtyState()
    {
        var history = new UndoHistory<string>(maxDepth: 3, StringComparer.Ordinal);
        history.Reset("v0", saved: "v0");
        Assert.False(history.IsDirty);
        Assert.False(history.CanUndo);

        Assert.False(history.Record("v0")); // identical snapshot is ignored
        Assert.True(history.Record("v1"));
        Assert.True(history.Record("v2"));
        Assert.True(history.Record("v3"));
        Assert.True(history.Record("v4"));
        Assert.Equal(3, history.UndoCount);
        Assert.True(history.IsDirty);

        Assert.True(history.TryUndo("v4", out var restored));
        Assert.Equal("v3", restored);
        Assert.True(history.CanRedo);

        history.MarkSaved("v3");
        Assert.False(history.IsDirty);

        Assert.True(history.TryRedo("v3", out var redone));
        Assert.Equal("v4", redone);
        Assert.True(history.IsDirty);
    }

    private sealed class DelegateImporter(Func<string, CancellationToken, Task<CadImportResult>> load) : ICadImporter
    {
        public Task<CadImportResult> LoadAsync(string path, CancellationToken cancellationToken = default) =>
            load(path, cancellationToken);
    }
}
