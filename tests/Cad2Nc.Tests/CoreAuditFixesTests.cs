using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using ACadSharp.Entities;
using ACadSharp.Tables;
using ACadSharp.Types.Units;
using Cad2Nc.Core;
using CSMath;
using NetTopologySuite.Geometries;
using DwgDocument = ACadSharp.CadDocument;

namespace Cad2Nc.Tests;

public sealed class CoreAuditFixesTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "cad2nc-core-audit-" + Guid.NewGuid().ToString("N"));
    public CoreAuditFixesTests() => Directory.CreateDirectory(directory);
    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static DwgDocument Drawing()
    {
        var drawing = new DwgDocument();
        drawing.Header.InsUnits = UnitsType.Millimeters;
        return drawing;
    }

    private static LwPolyline LwRect(double x, double y, double width, double height, Layer? layer = null)
    {
        var poly = new LwPolyline { IsClosed = true };
        if (layer is not null) poly.Layer = layer;
        poly.Vertices.AddRange([new(x, y), new(x + width, y), new(x + width, y + height), new(x, y + height)]);
        return poly;
    }

    [Fact]
    public void ConfigValidationCatchesMaxDepthPassesAndPreservesSafetyErrorsOverResolution()
    {
        var excessive = new ConversionConfig
        {
            Machining = new() { CuttingDepth = -10, MaxStepDown = 0.001, LayeredCutting = true }
        };
        var excessiveErrors = excessive.GetValidationErrors();
        Assert.Contains(nameof(MachiningConfig.MaxStepDown), excessiveErrors.Keys);
        Assert.Contains("1000", excessiveErrors[nameof(MachiningConfig.MaxStepDown)]);

        var boundary = new ConversionConfig
        {
            Machining = new() { CuttingDepth = -1, MaxStepDown = 0.001, LayeredCutting = true }
        };
        Assert.Empty(boundary.GetValidationErrors());
        Assert.Equal(1000, NcGenerator.DepthPasses(boundary).Count);

        var safetyVsResolution = ConfigurationDefaults.Lnc() with
        {
            Machining = ConfigurationDefaults.Lnc().Machining with
            {
                SafeZ = 10.0004,
                CuttingDepth = 20.0004,
                LeaveSkin = 18.0004
            },
            Machine = ConfigurationDefaults.Lnc().Machine with { ParkZ = 5.0004 }
        };
        var errors = safetyVsResolution.GetValidationErrors();
        Assert.Contains("高于板材上表面", errors[nameof(MachiningConfig.SafeZ)]);
        Assert.Contains("低于板材上表面", errors[nameof(MachiningConfig.CuttingDepth)]);
        Assert.Contains("小于板厚", errors[nameof(MachiningConfig.LeaveSkin)]);
        Assert.Contains("不能低于安全 Z", errors[nameof(MachineConfig.ParkZ)]);
    }

    [Fact]
    public void ConfigValidationChecksResolutionOnLeaveSkinMaxStepDownAndLargeFloats()
    {
        var largeExact = ConfigurationDefaults.Lnc() with
        {
            Machine = ConfigurationDefaults.Lnc().Machine with { ParkX = 131072.001, ParkY = 999999.999 }
        };
        Assert.Empty(largeExact.GetValidationErrors());

        var largeInvalid = ConfigurationDefaults.Lnc() with
        {
            Machine = ConfigurationDefaults.Lnc().Machine with { ParkX = 131072.0014 }
        };
        Assert.Contains(nameof(MachineConfig.ParkX), largeInvalid.GetValidationErrors().Keys);

        var badSkin = ConfigurationDefaults.Lnc() with
        {
            Machining = ConfigurationDefaults.Lnc().Machining with { LeaveSkin = 1.0004 }
        };
        Assert.Contains(nameof(MachiningConfig.LeaveSkin), badSkin.GetValidationErrors().Keys);

        var badStep = new ConversionConfig
        {
            Machining = new() { MaxStepDown = 2.0004 }
        };
        Assert.Contains(nameof(MachiningConfig.MaxStepDown), badStep.GetValidationErrors().Keys);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(double.Epsilon)]
    [InlineData(0.0005)]
    public void ToolDiameterBelowOneMicronIsRejected(double diameter)
    {
        var config = new ConversionConfig { Tool = new() { Diameter = diameter } };
        Assert.Contains(nameof(ToolConfig.Diameter), config.GetValidationErrors().Keys);
    }

    [Fact]
    public void LayeredLeaveSkinStepsDownToSkinBeforeFinalCut()
    {
        var lncLayered = ConfigurationDefaults.Lnc() with
        {
            Machining = ConfigurationDefaults.Lnc().Machining with
            {
                BoardThickness = 17,
                LeaveSkin = 1,
                MaxStepDown = 3,
                LayeredCutting = true,
                CuttingDepth = -0.1
            }
        };
        Assert.Empty(lncLayered.GetValidationErrors());
        Assert.Equal([14d, 11, 8, 5, 2, 1, -0.1], NcGenerator.DepthPasses(lncLayered));

        var exactSkin = lncLayered with
        {
            Machining = lncLayered.Machining with { LeaveSkin = 2 }
        };
        Assert.Equal([14d, 11, 8, 5, 2, -0.1], NcGenerator.DepthPasses(exactSkin));

        var unlayered = lncLayered with
        {
            Machining = lncLayered.Machining with { LayeredCutting = false }
        };
        Assert.Equal([1d, -0.1], NcGenerator.DepthPasses(unlayered));

        var tooManyWithSkin = lncLayered with
        {
            Machining = lncLayered.Machining with { BoardThickness = 2, LeaveSkin = 1, MaxStepDown = 0.001 }
        };
        // 1.0 / 0.001 = 1000 passes to skin + 1 final pass = 1001 > MaxDepthPasses (1000)
        Assert.Contains(nameof(MachiningConfig.MaxStepDown), tooManyWithSkin.GetValidationErrors().Keys);
    }

    [Fact]
    public void ContourConstructorAndPlanningRequestFingerprintEnforceGuardsAndOrdinalOrdering()
    {
        Assert.Throws<ArgumentNullException>(() => new Contour("C1", null!, PlannerTests.Polygon((0, 0), (10, 0), (10, 10), (0, 10))));
        Assert.Throws<ArgumentNullException>(() => new Contour("C1", "CUT", null!));

        var factory = new GeometryFactory();
        var shell = factory.CreateLinearRing([new(0, 0), new(20, 0), new(20, 20), new(0, 20), new(0, 0)]);
        var hole = factory.CreateLinearRing([new(5, 5), new(15, 5), new(15, 15), new(5, 15), new(5, 5)]);
        var withHole = factory.CreatePolygon(shell, new[] { hole });
        Assert.Throws<ArgumentException>(() => new Contour("C1", "CUT", withHole));

        var doc = PlannerTests.Document(
            PlannerTests.Rectangle("a", 0, 0, 10, 10),
            PlannerTests.Rectangle("A", 30, 0, 10, 10),
            PlannerTests.Rectangle("b", 60, 0, 10, 10));
        var req = new PlanningRequest(doc, new(), doc.DefaultSelection);
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var fpEn = req.Fingerprint;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("sv-SE");
            var fpSv = req.Fingerprint;
            Assert.Equal(fpEn, fpSv);
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    [Fact]
    public void NcGeneratorWriteHandlesEmptySourcePathAndLncPreservesDialectHeader()
    {
        var drawing = Drawing();
        drawing.Entities.Add(LwRect(0, 0, 1220, 2745));
        drawing.Entities.Add(LwRect(100, 100, 200, 150));
        var document = new CadGeometryExtractor().Extract(drawing).Document;
        Assert.Equal(string.Empty, document.SourcePath);

        var config = ConfigurationDefaults.Lnc();
        var plan = ToolpathPlanner.Generate(new(document, config, document.DefaultSelection));
        var code = NcGenerator.Generate(plan);
        var formatted = NcGenerator.FormatForMachine(code, config, windowsLineEndings: false);
        var lines = formatted.Split('\n');
        Assert.Equal("G54 G49 G90", lines[0]);
        Assert.Equal("T2", lines[1]);
        Assert.Equal("M03 S18000", lines[2]);
        Assert.Equal("G43 H2", lines[3]);
        Assert.StartsWith("G00 X", lines[4]);
        Assert.EndsWith(" Z45.000 F12000", lines[4]);
        Assert.NotEmpty(NcPlaybackParser.ParseGenerated(code, config).Motions);

        var output = Path.Combine(directory, "empty-source.nc");
        Assert.Equal(Path.GetFullPath(output), NcGenerator.Write(output, plan));
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void CurvedCadContoursWithExtremaAndOffsetMicroSegmentsGenerateValidNc()
    {
        var drawing = Drawing();
        drawing.Entities.Add(LwRect(0, 0, 1220, 2745));
        drawing.Entities.Add(new Circle { Center = new(300, 400, 0), Radius = 47.123 });
        drawing.Entities.Add(new Ellipse
        {
            Center = new(600, 400, 0),
            MajorAxisEndPoint = new(40, 17, 0),
            RadiusRatio = 0.618,
            StartParameter = 0,
            EndParameter = Math.Tau
        });
        var document = new CadGeometryExtractor().Extract(drawing).Document;
        var config = ConfigurationDefaults.Lnc();
        var plan = ToolpathPlanner.Generate(new(document, config, document.DefaultSelection));
        var code = NcGenerator.Generate(plan);
        var playback = NcPlaybackParser.ParseGenerated(code, config);
        Assert.Equal(2, plan.Toolpaths.Length);
        Assert.NotEmpty(playback.Motions);
    }

    [Fact]
    public void ClassifyContoursDoesNotMisclassifyPartWithSingleHoleAndNestedIslandAsSheet()
    {
        var drawing = Drawing();
        drawing.Entities.Add(LwRect(0, 0, 500, 400));
        drawing.Entities.Add(LwRect(50, 50, 300, 250));
        drawing.Entities.Add(LwRect(120, 100, 80, 80));
        var document = new CadGeometryExtractor().Extract(drawing).Document;
        Assert.Empty(ToolpathPlanner.FindSheetCandidates(document));
        Assert.All(document.Contours, contour => Assert.False(contour.IsOuterCandidate));
    }

    [Fact]
    public void MergeDuplicateRingsMergesAcrossPrecisionRoundingBoundary()
    {
        var factory = new GeometryFactory();
        Polygon MakeSquare(double offset) => factory.CreatePolygon([
            new(10 + offset, 10 + offset),
            new(110 + offset, 10 + offset),
            new(110 + offset, 110 + offset),
            new(10 + offset, 110 + offset),
            new(10 + offset, 10 + offset)
        ]);
        var first = new CadGeometryExtractor.RingRecord("CUT", MakeSquare(0.000000049), ["LWPOLYLINE"]);
        var second = new CadGeometryExtractor.RingRecord("CUT", MakeSquare(0.000000051), ["LWPOLYLINE"]);
        var merged = new CadGeometryExtractor().MergeDuplicateRings([first, second]);
        var retained = Assert.Single(merged);
        Assert.Equal(1, retained.MergedCount);
    }

    [Fact]
    public void AcuteCornerDoesNotTriggerFalseBranchingError()
    {
        var drawing = Drawing();
        var sharp = new LwPolyline { IsClosed = true };
        sharp.Vertices.AddRange([
            new(10, 1),
            new(0.005, 0.0004),
            new(0, 0),
            new(0.005, -0.0004),
            new(10, -1)
        ]);
        drawing.Entities.Add(sharp);
        var contour = Assert.Single(new CadGeometryExtractor().Extract(drawing).Document.Contours);
        Assert.True(contour.Area > 9);
    }

    [Fact]
    public void FlattenerSkipsSplineFrameControlVerticesClosedFitSplinesAndHiddenLayers()
    {
        var drawing = Drawing();

        // Spline-fit Polyline2D with interleaved SplineFrameControlPoint vertices (flag bit 16).
        var poly = new Polyline2D(new Vertex2D[]
        {
            new() { Location = new(0, 0, 0), Flags = (VertexFlags)8 },
            new() { Location = new(50, 50, 0), Flags = (VertexFlags)16 },
            new() { Location = new(20, 0, 0), Flags = (VertexFlags)8 },
            new() { Location = new(20, 10, 0), Flags = (VertexFlags)8 },
            new() { Location = new(0, 10, 0), Flags = (VertexFlags)8 }
        }, true);
        poly.Flags |= (PolylineFlags)4;
        drawing.Entities.Add(poly);

        // Closed fit-point Spline without repeated closing point.
        var closedFitSpline = new Spline { Degree = 3, Flags = SplineFlags.Closed };
        closedFitSpline.FitPoints.AddRange([
            new(100, 0, 0), new(120, 20, 0), new(100, 40, 0), new(80, 20, 0)
        ]);
        drawing.Entities.Add(closedFitSpline);

        // Invisible entity, OFF layer, and FROZEN layer entities must all be filtered out.
        var invisible = LwRect(200, 0, 20, 20);
        invisible.IsInvisible = true;
        drawing.Entities.Add(invisible);

        var offLayer = new Layer("OFF_LAYER") { IsOn = false };
        drawing.Layers.Add(offLayer);
        drawing.Entities.Add(LwRect(250, 0, 20, 20, offLayer));

        var frozenLayer = new Layer("FROZEN_LAYER") { Flags = LayerFlags.Frozen };
        drawing.Layers.Add(frozenLayer);
        drawing.Entities.Add(LwRect(300, 0, 20, 20, frozenLayer));

        var contours = new CadGeometryExtractor().Extract(drawing).Document.Contours;
        Assert.Equal(2, contours.Length);
        Assert.Contains(contours, c => Math.Abs(c.Area - 200) < 1e-6);
        Assert.Contains(contours, c => c.Bounds.MinX >= 75 && c.Bounds.MaxX <= 125);
    }

    [Fact]
    public void PlannerEnforcesOutsideVsInsideClearanceAllowsCutoutIslandsAndProtectsUnselectedStockHosts()
    {
        // Island inside a selected Inside cutout succeeds when clearance >= Tool.Diameter (6 mm)
        var docValid = PlannerTests.Document(
            PlannerTests.Rectangle("PART", 0, 0, 200, 200),
            PlannerTests.Rectangle("HOLE", 20, 20, 160, 160),
            PlannerTests.Rectangle("ISLAND", 60, 60, 80, 80));
        var plan = ToolpathPlanner.Generate(PlannerTests.Request(docValid, null,
            ("PART", true, CutSide.Outside),
            ("HOLE", true, CutSide.Inside),
            ("ISLAND", true, CutSide.Outside)));
        Assert.Equal(3, plan.Toolpaths.Length);
        Assert.DoesNotContain(plan.Diagnostics, d => d.Code == "nested_outside");

        // Island too close to the selected Inside cutout fails with plan.outside_clearance
        var docTight = PlannerTests.Document(
            PlannerTests.Rectangle("PART", 0, 0, 200, 200),
            PlannerTests.Rectangle("HOLE", 20, 20, 160, 160),
            PlannerTests.Rectangle("ISLAND", 22, 22, 156, 156));
        var err = Assert.Throws<ToolpathGenerationException>(() => ToolpathPlanner.Generate(PlannerTests.Request(docTight, null,
            ("PART", true, CutSide.Outside),
            ("HOLE", true, CutSide.Inside),
            ("ISLAND", true, CutSide.Outside))));
        Assert.Contains("间隙", err.Message);

        // Unselected stock host is NOT shrunk by -EdgeAllowance when validating an inner hole
        var docStockHole = PlannerTests.Document(
            PlannerTests.Rectangle("STOCK", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("HOLE", 1.5, 1.5, 20, 20));
        var config = new ConversionConfig { Machining = new() { EdgeAllowance = 1 } };
        var stockHolePlan = ToolpathPlanner.Generate(PlannerTests.Request(docStockHole, config,
            ("STOCK", false, CutSide.Outside),
            ("HOLE", true, CutSide.Inside)));
        Assert.Single(stockHolePlan.Toolpaths);
    }

    [Fact]
    public void BatchGeneratorDeduplicatesDiagnosticsUsesNaturalSheetOrderAndWritesValidatedCode()
    {
        var docDiagnostic = new Diagnostic("units.unspecified", "图纸未声明单位", DiagnosticSeverity.Warning);
        var document = new CadDocument("layout.dxf", "hash", [
            PlannerTests.Rectangle("C10", 300, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("P10", 310, 10, 20, 20),
            PlannerTests.Rectangle("C2", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("P2", 10, 10, 20, 20)
        ], [docDiagnostic]);

        var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc());
        Assert.True(result.Succeeded);
        Assert.Equal(["C2", "C10"], result.Programs.Select(p => p.SheetContourId));
        Assert.Single(result.Diagnostics, d => d.Code == "units.unspecified");
        Assert.Single(result.Diagnostics, d => d.Code == "plan.workholding_unmodeled");

        var outputDir = Path.Combine(directory, "batch");
        var written = BatchNcGenerator.Write(outputDir, result);
        Assert.Equal(2, written.Length);
        Assert.Equal(NcGenerator.FormatForMachine(result.Programs[0].Code, ConfigurationDefaults.Lnc(), true),
            File.ReadAllText(written[0], Encoding.ASCII));
    }

    [Fact]
    public void NcPlaybackHandlesG80WithMotionArcDriftAndTrailingCommentsAfterM30()
    {
        var safeLine = NcDocumentReader.Parse("G00 G17 G40 G49 G80 G90\nG00 X0 Y0 Z5\nG01 X10 F60\nM30\n");
        Assert.Null(safeLine.PlaybackError);
        Assert.Single(safeLine.Program!.Motions);

        var reversedSafeLine = NcDocumentReader.Parse("G80 G00 X0 Y0 Z5\nG01 X10 F60\nM30\n");
        Assert.Null(reversedSafeLine.PlaybackError);
        Assert.Single(reversedSafeLine.Program!.Motions);

        // Full circle with 1e-12 Y-drift (positive tiny angle delta) stays full 2*pi
        var fullCircleDrift = NcDocumentReader.Parse("G21 G17 G90 G91.1\nG0 X10 Y0 Z0\nG3 X10 Y0.000000000001 I-10 J0 F60\n");
        Assert.Null(fullCircleDrift.PlaybackError);
        var arcMotion = Assert.Single(fullCircleDrift.Program!.Motions);
        Assert.Equal(Math.Tau, arcMotion.Arc!.SweepAngle, 6);

        // PATH/PASS comments appearing after M30 must not inflate OperationCount
        var withTrailingComment = NcPlaybackParser.Parse(
            "G21 G17 G90 G94\nG00 X0 Y0 Z5\n(PATH 1 PASS 1/1: PART)\nG01 Z-1 F60\nM30\n(PATH 2 PASS 1/1: AFTER END)\n");
        var motion = Assert.Single(withTrailingComment.Motions);
        Assert.Equal(1, motion.OperationNumber);
        Assert.Equal(1, motion.OperationCount);
    }

    [Fact]
    public async Task NcDocumentReaderSupportsUtf32BomsAndWrapsMalformedBomAsInvalidData()
    {
        const string source = "G0 X0 Y0 Z5\nG1 X10 F60\n";
        var utf32LePath = Path.Combine(directory, "utf32le.nc");
        await File.WriteAllBytesAsync(utf32LePath,
            new byte[] { 0xFF, 0xFE, 0x00, 0x00 }.Concat(new UTF32Encoding(false, false).GetBytes(source)).ToArray());
        var leDoc = await NcDocumentReader.ReadAsync(utf32LePath);
        Assert.Null(leDoc.PlaybackError);
        Assert.Equal(source, leDoc.Code);
        Assert.Single(leDoc.Program!.Motions);

        var utf32BePath = Path.Combine(directory, "utf32be.nc");
        await File.WriteAllBytesAsync(utf32BePath,
            new byte[] { 0x00, 0x00, 0xFE, 0xFF }.Concat(new UTF32Encoding(true, false).GetBytes(source)).ToArray());
        var beDoc = await NcDocumentReader.ReadAsync(utf32BePath);
        Assert.Null(beDoc.PlaybackError);
        Assert.Equal(source, beDoc.Code);

        var malformedUtf8Bom = Path.Combine(directory, "bad-utf8-bom.nc");
        await File.WriteAllBytesAsync(malformedUtf8Bom, new byte[] { 0xEF, 0xBB, 0xBF, 0xFF, 0xFE });
        await Assert.ThrowsAsync<InvalidDataException>(() => NcDocumentReader.ReadAsync(malformedUtf8Bom));

        var malformedUtf16Bom = Path.Combine(directory, "bad-utf16-bom.nc");
        await File.WriteAllBytesAsync(malformedUtf16Bom, new byte[] { 0xFF, 0xFE, 0x41 });
        await Assert.ThrowsAsync<InvalidDataException>(() => NcDocumentReader.ReadAsync(malformedUtf16Bom));
    }

    [Fact]
    public void AtomicFileGuardsRootPathAndSupportsLongTargetFilenames()
    {
        var root = Path.GetPathRoot(directory)!;
        Assert.Throws<ArgumentException>(() => AtomicFile.WriteText(root, "abc", Encoding.ASCII));

        var longName = new string('a', 180) + ".nc";
        var target = Path.Combine(directory, longName);
        var written = AtomicFile.WriteText(target, "G00 Z5\n", Encoding.ASCII);
        Assert.Equal(Path.GetFullPath(target), written);
        Assert.Equal("G00 Z5\n", File.ReadAllText(written, Encoding.ASCII));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public void CadEntityFlattenerResetsAllPerCallStateSafelyAcrossReusedFlattenCalls()
    {
        var flattener = new CadEntityFlattener(ImportOptions.Interactive());

        var firstDrawing = Drawing();
        var elevated = LwRect(0, 0, 50, 40);
        elevated.Elevation = 15;
        firstDrawing.Entities.Add(elevated);
        firstDrawing.Entities.Add(new Line { StartPoint = new(5, 5, 15), EndPoint = new(5, 5, 15) }); // degenerate
        firstDrawing.Entities.Add(new TextEntity { Value = "NOTE", InsertPoint = new(10, 10, 15) }); // ignored

        var firstLines = flattener.Flatten(firstDrawing, 1.0);
        Assert.Single(firstLines);
        Assert.Equal(15, flattener.Elevation, 6);
        Assert.NotEmpty(flattener.Ignored);
        Assert.Contains(flattener.Diagnostics, d => d.Code == "geometry.degenerate_skipped");

        var secondDrawing = Drawing();
        secondDrawing.Entities.Add(LwRect(100, 100, 80, 60));

        var secondLines = flattener.Flatten(secondDrawing, 1.0);
        Assert.Single(secondLines);
        Assert.Single(firstLines); // previously returned list was not cleared or mutated
        Assert.Equal(0, flattener.Elevation, 6);
        Assert.Empty(flattener.Ignored);
        Assert.Empty(flattener.Diagnostics);
        Assert.True(secondLines[0].Line.EnvelopeInternal.MinX >= 99);
    }

    [Fact]
    public void TolerantLayerPolygonizerIsolatesGeometryExceptionsButPropagatesUnexpectedInternalErrors()
    {
        var factory = new GeometryFactory();
        var cleanSquare = factory.CreateLineString([new(0, 0), new(20, 0), new(20, 20), new(0, 20), new(0, 0)]);
        var secondSquare = factory.CreateLineString([new(100, 0), new(120, 0), new(120, 20), new(100, 20), new(100, 0)]);
        CadLineRecord[] lines =
        [
            new("CUT", "LWPOLYLINE", "1", cleanSquare),
            new("CUT", "LWPOLYLINE", "2", secondSquare),
        ];

        // Expected TopologyException on second component is isolated while the clean component still extracts.
        var topologyPolygonizer = new TolerantLayerPolygonizer(
            ImportOptions.Interactive(),
            factory,
            (component, _) =>
            {
                if (component[0].Handle == "2")
                    throw new TopologyException("Simulated NTS robustness failure");
                return component[0].Line;
            });
        var rings = new List<CadGeometryExtractor.RingRecord>();
        var diagnostics = new List<Diagnostic>();
        topologyPolygonizer.PolygonizeLayerTolerant(
            "CUT", lines, 1e-4, rings, new(StringComparer.Ordinal), new(), diagnostics, CancellationToken.None);

        Assert.Single(rings);
        Assert.Equal(400, rings[0].Polygon.Area, 6);
        Assert.Contains(diagnostics, d => d.Code == "geometry.isolated_conflict");

        // Unexpected internal bug (NullReferenceException) must propagate instead of being mislabeled as crossing linework.
        var buggyPolygonizer = new TolerantLayerPolygonizer(
            ImportOptions.Interactive(),
            factory,
            (_, _) => throw new NullReferenceException("Simulated internal bug"));
        Assert.Throws<NullReferenceException>(() => buggyPolygonizer.PolygonizeLayerTolerant(
            "CUT", lines, 1e-4, [], new(StringComparer.Ordinal), new(), [], CancellationToken.None));
    }

    [Fact]
    public void PlanningRequestFingerprintCachesWithoutBreakingRecordEqualityOrWithCopies()
    {
        var doc = PlannerTests.Document(
            PlannerTests.Rectangle("A", 0, 0, 20, 20),
            PlannerTests.Rectangle("B", 40, 0, 20, 20));
        var selection = doc.DefaultSelection;
        var req1 = new PlanningRequest(doc, new(), selection);
        var req2 = new PlanningRequest(doc, new(), selection);

        var fp1 = req1.Fingerprint;
        Assert.True(ReferenceEquals(fp1, req1.Fingerprint));
        Assert.Equal(req1, req2);
        Assert.Equal(fp1, req2.Fingerprint);

        var modified = req1 with { Selection = req1.Selection.SetItem("B", new(false)) };
        Assert.NotEqual(fp1, modified.Fingerprint);
        Assert.True(ReferenceEquals(modified.Fingerprint, modified.Fingerprint));
    }
}
