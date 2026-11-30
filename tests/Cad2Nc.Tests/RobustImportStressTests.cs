using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Tables;
using ACadSharp.Types.Units;
using Cad2Nc.Application;
using Cad2Nc.Core;
using CSMath;
using NetTopologySuite.Geometries;
using Xunit.Abstractions;
using DwgDocument = ACadSharp.CadDocument;

namespace Cad2Nc.Tests;

public sealed class RobustImportStressTests : IDisposable
{
    private readonly ITestOutputHelper output;
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "cad2nc-stress-" + Guid.NewGuid().ToString("N"));

    public RobustImportStressTests(ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, recursive: true);
    }

    private static DwgDocument Drawing()
    {
        var drawing = new DwgDocument();
        drawing.Header.InsUnits = UnitsType.Millimeters;
        return drawing;
    }

    private static LwPolyline LwRect(double x, double y, double width, double height, Layer? layer = null, double elevation = 0)
    {
        var poly = new LwPolyline { IsClosed = true, Elevation = elevation };
        if (layer is not null) poly.Layer = layer;
        poly.Vertices.AddRange([
            new(x, y),
            new(x + width, y),
            new(x + width, y + height),
            new(x, y + height)
        ]);
        return poly;
    }

    private static CadImportResult ExtractStrict(DwgDocument drawing, ImportOptions? options = null) =>
        new CadGeometryExtractor(options).Extract(drawing);

    private static CadImportResult ExtractInteractive(DwgDocument drawing, ImportOptions? options = null) =>
        new CadGeometryExtractor(options ?? ImportOptions.Interactive()).Extract(drawing);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeCoordinateOneMillionMmMixedGeometryExtractsCleanly(bool interactive)
    {
        const double ox = 1_000_000.0;
        const double oy = 1_000_000.0;
        var drawing = Drawing();

        // 1. Rounded rectangle from 4 lines + 4 tangent quarter arcs with 1e-10 mm ULP corner noise
        const double xL = ox + 100.0, xR = ox + 340.0, yB = oy + 100.0, yT = oy + 260.0, r = 20.0;
        drawing.Entities.Add(new Line { StartPoint = new(xL + r, yT, 0), EndPoint = new(xR - r, yT + 1e-10, 0) });
        drawing.Entities.Add(new Line { StartPoint = new(xR + 1e-10, yT - r, 0), EndPoint = new(xR, yB + r, 0) });
        drawing.Entities.Add(new Line { StartPoint = new(xR - r, yB, 0), EndPoint = new(xL + r, yB - 1e-10, 0) });
        drawing.Entities.Add(new Line { StartPoint = new(xL - 1e-10, yB + r, 0), EndPoint = new(xL, yT - r, 0) });
        drawing.Entities.Add(new Arc { Center = new(xL + r, yT - r, 0), Radius = r, StartAngle = Math.PI / 2, EndAngle = Math.PI });
        drawing.Entities.Add(new Arc { Center = new(xL + r, yB + r, 0), Radius = r, StartAngle = Math.PI, EndAngle = 1.5 * Math.PI });
        drawing.Entities.Add(new Arc { Center = new(xR - r, yB + r, 0), Radius = r, StartAngle = 1.5 * Math.PI, EndAngle = 0 });
        drawing.Entities.Add(new Arc { Center = new(xR - r, yT - r, 0), Radius = r, StartAngle = 0, EndAngle = Math.PI / 2 });

        // 2. Full Ellipse
        drawing.Entities.Add(new Ellipse
        {
            Center = new(ox + 500, oy + 180, 0),
            MajorAxisEndPoint = new(45, 15, 0),
            RadiusRatio = 0.6,
            StartParameter = 0,
            EndParameter = Math.Tau
        });

        // 3. Closed LwPolyline slot with semicircle bulges
        var slot = new LwPolyline { IsClosed = true };
        slot.Vertices.AddRange([
            new(ox + 700, oy + 100) { Bulge = 0 },
            new(ox + 820, oy + 100) { Bulge = 1 },
            new(ox + 820, oy + 160) { Bulge = 0 },
            new(ox + 700, oy + 160) { Bulge = 1 }
        ]);
        drawing.Entities.Add(slot);

        // 4. Closed rational NURBS spline (circle of radius 40)
        var spline = new Spline { Degree = 2, Flags = SplineFlags.Closed | SplineFlags.Rational };
        const double scx = ox + 1000, scy = oy + 180, sr = 40;
        spline.ControlPoints.AddRange([
            new(scx + sr, scy, 0), new(scx + sr, scy + sr, 0), new(scx, scy + sr, 0),
            new(scx - sr, scy + sr, 0), new(scx - sr, scy, 0), new(scx - sr, scy - sr, 0),
            new(scx, scy - sr, 0), new(scx + sr, scy - sr, 0), new(scx + sr, scy, 0)
        ]);
        spline.Weights.AddRange(Enumerable.Range(0, 9).Select(i => i % 2 == 0 ? 1.0 : Math.Sqrt(0.5)));
        spline.Knots.AddRange(new double[] { 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 4 });
        drawing.Entities.Add(spline);

        // 5. 45-degree rotated 40x20 rectangular mortise slot with 1e-10 mm corner gaps
        var c = Math.Cos(Math.PI / 4);
        var s = Math.Sin(Math.PI / 4);
        XYZ Rot(double u, double v) => new(ox + 1200 + u * c - v * s, oy + 180 + u * s + v * c, 0);
        var p0 = Rot(0, 0);
        var p1 = Rot(40, 0);
        var p2 = Rot(40, 20);
        var p3 = Rot(0, 20);
        drawing.Entities.Add(new Line { StartPoint = p0, EndPoint = new(p1.X + 1e-10, p1.Y - 1e-10, 0) });
        drawing.Entities.Add(new Line { StartPoint = p1, EndPoint = new(p2.X + 1e-10, p2.Y + 1e-10, 0) });
        drawing.Entities.Add(new Line { StartPoint = p2, EndPoint = new(p3.X - 1e-10, p3.Y + 1e-10, 0) });
        drawing.Entities.Add(new Line { StartPoint = p3, EndPoint = new(p0.X - 1e-10, p0.Y - 1e-10, 0) });

        var result = interactive ? ExtractInteractive(drawing) : ExtractStrict(drawing);
        Assert.Equal(5, result.Document.Contours.Length);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is "geometry.open_linework" or "geometry.isolated_conflict");

        var expectedRoundedArea = 240 * 160 - (4 - Math.PI) * r * r;
        Assert.Contains(result.Document.Contours, cnt => Math.Abs(cnt.Area - expectedRoundedArea) < 1.0);
        var expectedSlotArea = 120 * 60 + Math.PI * 30 * 30;
        Assert.Contains(result.Document.Contours, cnt => Math.Abs(cnt.Area - expectedSlotArea) < 2.0);
        var expectedSplineArea = Math.PI * sr * sr;
        Assert.Contains(result.Document.Contours, cnt => Math.Abs(cnt.Area - expectedSplineArea) < 2.0);
        Assert.Contains(result.Document.Contours, cnt => Math.Abs(cnt.Area - 800.0) < 0.1);
    }

    [Fact]
    public void ExactAndCoveredCollinearDuplicateLinesDeduplicateInInteractiveModeAndFailInStrictMode()
    {
        var drawing = Drawing();
        var cut = new Layer("CUT");
        drawing.Layers.Add(cut);

        // Base 200x100 rectangle from 4 lines
        drawing.Entities.Add(new Line { StartPoint = new(0, 0, 0), EndPoint = new(200, 0, 0), Layer = cut });
        drawing.Entities.Add(new Line { StartPoint = new(200, 0, 0), EndPoint = new(200, 100, 0), Layer = cut });
        drawing.Entities.Add(new Line { StartPoint = new(200, 100, 0), EndPoint = new(0, 100, 0), Layer = cut });
        drawing.Entities.Add(new Line { StartPoint = new(0, 100, 0), EndPoint = new(0, 0, 0), Layer = cut });

        // Exact copy-pasted duplicate (reversed direction) on bottom edge
        drawing.Entities.Add(new Line { StartPoint = new(200, 0, 0), EndPoint = new(0, 0, 0), Layer = cut });
        // Shorter covered collinear duplicate strictly inside top edge
        drawing.Entities.Add(new Line { StartPoint = new(40, 100, 0), EndPoint = new(160, 100, 0), Layer = cut });

        Assert.Throws<CadImportException>(() => ExtractStrict(drawing));

        var interactive = ExtractInteractive(drawing);
        var contour = Assert.Single(interactive.Document.Contours);
        Assert.Equal("CUT", contour.Layer);
        Assert.Equal(20_000, contour.Area, 3);
        var dupDiag = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.duplicate_edges");
        Assert.Equal(DiagnosticSeverity.Information, dupDiag.Severity);
        Assert.True(dupDiag.Count >= 2);
        Assert.DoesNotContain(interactive.Diagnostics, d => d.Code == "geometry.isolated_conflict");
    }

    [Fact]
    public void DirtyCrossingConstructionSketchOnSameLayerIsIsolatedWhileCleanPartsExtract()
    {
        var drawing = Drawing();
        var parts = new Layer("PARTS");
        drawing.Layers.Add(parts);

        // Two clean parts on PARTS
        drawing.Entities.Add(LwRect(0, 0, 100, 80, parts));
        drawing.Entities.Add(LwRect(200, 0, 120, 80, parts));

        // Dirty crossing/branching sketch on the SAME layer around (550, 350)
        drawing.Entities.Add(LwRect(500, 300, 100, 100, parts));
        drawing.Entities.Add(new Line { StartPoint = new(500, 350, 0), EndPoint = new(600, 350, 0), Layer = parts });
        drawing.Entities.Add(new Line { StartPoint = new(550, 300, 0), EndPoint = new(550, 400, 0), Layer = parts });

        Assert.Throws<CadImportException>(() => ExtractStrict(drawing));

        var interactive = ExtractInteractive(drawing);
        Assert.Equal(2, interactive.Document.Contours.Length);
        Assert.Contains(interactive.Document.Contours, c => Math.Abs(c.Area - 8_000) < 1e-3);
        Assert.Contains(interactive.Document.Contours, c => Math.Abs(c.Area - 9_600) < 1e-3);
        // Dirty component must NOT invent cut boundaries
        Assert.DoesNotContain(interactive.Document.Contours, c => c.Bounds.MinX >= 490);

        var conflict = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.isolated_conflict");
        Assert.Equal(DiagnosticSeverity.Warning, conflict.Severity);
        Assert.True(conflict.RequiresConfirmation);
        Assert.Contains("PARTS", conflict.Message);
        Assert.Matches(@"\(\d+\.\d+,\s*\d+\.\d+\)", conflict.Message);
    }

    [Fact]
    public void DirtyAnnotationLayerWithCrossingLinesDoesNotBlockCleanCuttingLayer()
    {
        var drawing = Drawing();
        var cut = new Layer("CUT");
        var annot = new Layer("ANNOT");
        drawing.Layers.Add(cut);
        drawing.Layers.Add(annot);

        drawing.Entities.Add(LwRect(0, 0, 300, 200, cut));
        drawing.Entities.Add(new Circle { Center = new(500, 100, 0), Radius = 40, Layer = cut });

        // Crossing crosshair + T-junction on ANNOT layer
        drawing.Entities.Add(new Line { StartPoint = new(0, 0, 0), EndPoint = new(200, 200, 0), Layer = annot });
        drawing.Entities.Add(new Line { StartPoint = new(0, 200, 0), EndPoint = new(200, 0, 0), Layer = annot });
        drawing.Entities.Add(new Line { StartPoint = new(100, 0, 0), EndPoint = new(100, 200, 0), Layer = annot });

        Assert.Throws<CadImportException>(() => ExtractStrict(drawing));

        var interactive = ExtractInteractive(drawing);
        Assert.Equal(2, interactive.Document.Contours.Length);
        Assert.All(interactive.Document.Contours, c => Assert.Equal("CUT", c.Layer));
        var conflict = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.isolated_conflict");
        Assert.Equal(DiagnosticSeverity.Warning, conflict.Severity);
        Assert.True(conflict.RequiresConfirmation);
        Assert.Contains("ANNOT", conflict.Message);
    }

    [Fact]
    public void DegenerateZeroLengthLineSinglePointPolylineAndCoincidentBulgeSkipCleanly()
    {
        var drawing = Drawing();
        drawing.Entities.Add(LwRect(0, 0, 150, 90));

        // Zero-length LINE
        drawing.Entities.Add(new Line { StartPoint = new(50, 50, 0), EndPoint = new(50, 50, 0) });

        // Single-point LWPOLYLINE
        var singlePt = new LwPolyline { IsClosed = false };
        singlePt.Vertices.Add(new(75, 75));
        drawing.Entities.Add(singlePt);

        // Coincident LWPOLYLINE vertices carrying non-zero bulge (both standalone and embedded in closed shape)
        var coincidentBulge = new LwPolyline { IsClosed = false };
        coincidentBulge.Vertices.AddRange([
            new(10, 10) { Bulge = 1.0 },
            new(10, 10) { Bulge = 0.0 }
        ]);
        drawing.Entities.Add(coincidentBulge);

        var rectWithZeroBulge = new LwPolyline { IsClosed = true };
        rectWithZeroBulge.Vertices.AddRange([
            new(300, 0),
            new(400, 0) { Bulge = 0.75 },
            new(400, 0), // coincident endpoint right after non-zero bulge
            new(400, 80),
            new(300, 80)
        ]);
        drawing.Entities.Add(rectWithZeroBulge);

        var result = ExtractInteractive(drawing);
        Assert.Equal(2, result.Document.Contours.Length);
        Assert.Contains(result.Document.Contours, c => Math.Abs(c.Area - 13_500) < 1e-3);
        Assert.Contains(result.Document.Contours, c => Math.Abs(c.Area - 8_000) < 1e-3);

        var degen = Assert.Single(result.Diagnostics, d => d.Code == "geometry.degenerate_skipped");
        Assert.Equal(DiagnosticSeverity.Information, degen.Severity);
        Assert.True(degen.Count >= 4);
    }

    [Fact]
    public void ZeroWidthMicroBacktrackIsCleanedWhileBowTieSelfIntersectionIsIsolated()
    {
        var drawing = Drawing();

        // 1. Closed rectangle with an interior zero-width micro-backtrack spike (A -> B -> A)
        var backtrackRect = new LwPolyline { IsClosed = true };
        backtrackRect.Vertices.AddRange([
            new(0, 0),
            new(100, 0),
            new(100, 20), // micro-backtrack out
            new(100, 0),  // back to A
            new(200, 0),
            new(200, 60),
            new(0, 60)
        ]);
        drawing.Entities.Add(backtrackRect);

        // 2. Clean control part on same layer
        drawing.Entities.Add(LwRect(300, 0, 80, 60));

        // 3. True bow-tie self-intersection on same layer (crossing at (520, 20))
        var bowTie = new LwPolyline { IsClosed = true };
        bowTie.Vertices.AddRange([new(500, 0), new(540, 40), new(500, 40), new(540, 0)]);
        drawing.Entities.Add(bowTie);

        // Strict mode rejects self-intersection
        Assert.Contains("Self-intersecting", Assert.Throws<CadImportException>(() => ExtractStrict(drawing)).Message);

        // Interactive mode cleans the backtrack, keeps the clean parts, and isolates the bow-tie
        var interactive = ExtractInteractive(drawing);
        Assert.Equal(2, interactive.Document.Contours.Length);
        Assert.Contains(interactive.Document.Contours, c => Math.Abs(c.Area - 12_000) < 1e-3);
        Assert.Contains(interactive.Document.Contours, c => Math.Abs(c.Area - 4_800) < 1e-3);
        Assert.DoesNotContain(interactive.Document.Contours, c => c.Bounds.MinX >= 490);

        var backtrackDiag = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.backtrack_cleaned");
        Assert.Equal(DiagnosticSeverity.Information, backtrackDiag.Severity);

        var selfIntDiag = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.self_intersecting_skipped");
        Assert.Equal(DiagnosticSeverity.Warning, selfIntDiag.Severity);
        Assert.True(selfIntDiag.RequiresConfirmation);
        Assert.Contains("520.00", selfIntDiag.Message);
        Assert.Contains("20.00", selfIntDiag.Message);
    }

    [Fact]
    public void ConsecutiveCoincidentFitPointsOnOpenAndClosedSplineImportCleanly()
    {
        var drawing = Drawing();

        // Open fit-point spline with consecutive duplicate fit points, closed by a bottom chord line
        var openSpline = new Spline { Degree = 3 };
        openSpline.FitPoints.AddRange([
            new(0, 0, 0),
            new(0, 0, 0),
            new(40, 50, 0),
            new(40, 50, 0),
            new(80, 0, 0)
        ]);
        drawing.Entities.Add(openSpline);
        drawing.Entities.Add(new Line { StartPoint = new(80, 0, 0), EndPoint = new(0, 0, 0) });

        // Closed fit-point spline with consecutive duplicate fit points
        var closedSpline = new Spline { Degree = 3, Flags = SplineFlags.Closed };
        closedSpline.FitPoints.AddRange([
            new(200, 0, 0),
            new(260, 0, 0),
            new(260, 0, 0),
            new(260, 60, 0),
            new(200, 60, 0),
            new(200, 60, 0)
        ]);
        drawing.Entities.Add(closedSpline);

        var result = ExtractInteractive(drawing);
        Assert.Equal(2, result.Document.Contours.Length);
        var dedupDiag = Assert.Single(result.Diagnostics, d => d.Code == "geometry.spline_fit_deduplicated");
        Assert.Equal(DiagnosticSeverity.Information, dedupDiag.Severity);
        Assert.True(dedupDiag.Count >= 4);
    }

    [Fact]
    public void MultiZElevationProjectsWithConfirmationInInteractiveModeAndRejectsInStrictMode()
    {
        var drawing = Drawing();
        drawing.Entities.Add(LwRect(0, 0, 200, 100, elevation: 0));
        // Z=18 elevated part/line
        drawing.Entities.Add(LwRect(300, 0, 120, 80, elevation: 18));
        drawing.Entities.Add(new Line { StartPoint = new(500, 0, 18), EndPoint = new(600, 0, 18) });

        Assert.Contains("multiple Z", Assert.Throws<CadImportException>(() => ExtractStrict(drawing)).Message);

        var interactive = ExtractInteractive(drawing);
        Assert.Equal(2, interactive.Document.Contours.Length);
        var multiZ = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.multi_z_projected");
        Assert.Equal(DiagnosticSeverity.Warning, multiZ.Severity);
        Assert.True(multiZ.RequiresConfirmation);
        Assert.Contains("18", multiZ.Message);
        Assert.DoesNotContain(interactive.Diagnostics, d => d.Code == "geometry.elevation");
    }

    [Fact]
    public void UnresolvedXrefAndProxyEntitySkipWithConfirmationInInteractiveModeAndRejectInStrictMode()
    {
        // Strict: XREF alone throws
        var xrefOnly = Drawing();
        xrefOnly.Entities.Add(LwRect(0, 0, 100, 50));
        var extStrict = new BlockRecord("XREF_FRAME");
        extStrict.BlockEntity.XRefPath = "frame_missing.dwg";
        xrefOnly.BlockRecords.Add(extStrict);
        xrefOnly.Entities.Add(new Insert(extStrict));
        Assert.Contains("external-reference", Assert.Throws<CadImportException>(() => ExtractStrict(xrefOnly)).Message);

        // Strict: ACAD_PROXY_ENTITY alone throws
        var proxyOnly = Drawing();
        proxyOnly.Entities.Add(LwRect(0, 0, 100, 50));
        proxyOnly.Entities.Add(new ProxyEntity());
        Assert.Contains("ACAD_PROXY_ENTITY", Assert.Throws<CadImportException>(() => ExtractStrict(proxyOnly)).Message);

        // Interactive: both XREF and ACAD_PROXY_ENTITY skipped with RequiresConfirmation warnings while clean part extracts
        var combined = Drawing();
        combined.Entities.Add(LwRect(0, 0, 180, 90));
        var extBlock = new BlockRecord("XREF_TITLE");
        extBlock.BlockEntity.XRefPath = "titleblock.dwg";
        combined.BlockRecords.Add(extBlock);
        combined.Entities.Add(new Insert(extBlock));
        combined.Entities.Add(new ProxyEntity());

        var interactive = ExtractInteractive(combined);
        var contour = Assert.Single(interactive.Document.Contours);
        Assert.Equal(16_200, contour.Area, 3);

        var xrefDiag = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.unresolved_xref");
        Assert.Equal(DiagnosticSeverity.Warning, xrefDiag.Severity);
        Assert.True(xrefDiag.RequiresConfirmation);
        Assert.Equal(1, xrefDiag.Count);

        var proxyDiag = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.proxy_skipped");
        Assert.Equal(DiagnosticSeverity.Warning, proxyDiag.Severity);
        Assert.True(proxyDiag.RequiresConfirmation);
        Assert.Equal(1, proxyDiag.Count);
    }

    [Fact]
    public void CrossLayerIdenticalClosedContoursDeduplicateInInteractiveModeAndRejectInStrictMode()
    {
        var drawing = Drawing();
        var layerA = new Layer("LAYER_A");
        var layerB = new Layer("LAYER_B");
        drawing.Layers.Add(layerA);
        drawing.Layers.Add(layerB);

        drawing.Entities.Add(LwRect(0, 0, 150, 100, layerA));
        drawing.Entities.Add(LwRect(0, 0, 150, 100, layerB));
        drawing.Entities.Add(LwRect(300, 0, 80, 80, layerB));

        Assert.Contains("Identical", Assert.Throws<CadImportException>(() => ExtractStrict(drawing)).Message);

        var interactive = ExtractInteractive(drawing);
        Assert.Equal(2, interactive.Document.Contours.Length);
        Assert.Single(interactive.Document.Contours, c => c.Layer == "LAYER_A" && Math.Abs(c.Area - 15_000) < 1e-3);
        Assert.Single(interactive.Document.Contours, c => c.Layer == "LAYER_B" && Math.Abs(c.Area - 6_400) < 1e-3);

        var dup = Assert.Single(interactive.Diagnostics, d => d.Code == "geometry.cross_layer_duplicate");
        Assert.Equal(DiagnosticSeverity.Warning, dup.Severity);
        Assert.True(dup.RequiresConfirmation);
        Assert.Contains("LAYER_A", dup.Message);
        Assert.Contains("LAYER_B", dup.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MirroredAndArrayedInsertBlocksWithArcsAndBulgesExtractAccurately(bool interactive)
    {
        var drawing = Drawing();
        var block = new BlockRecord("ARCH_PART");

        // Shape 1 inside block: D-shaped LwPolyline with semicircle bulge (40x20 box + R10 semicircle)
        var dPoly = new LwPolyline { IsClosed = true };
        dPoly.Vertices.AddRange([
            new(0, 0),
            new(40, 0) { Bulge = 1 }, // semicircle bulge on right side
            new(40, 20),
            new(0, 20)
        ]);
        block.Entities.Add(dPoly);

        // Shape 2 inside block: semicircle Arc + closing Line (R10)
        block.Entities.Add(new Arc { Center = new(20, 40, 0), Radius = 10, StartAngle = 0, EndAngle = Math.PI });
        block.Entities.Add(new Line { StartPoint = new(10, 40, 0), EndPoint = new(30, 40, 0) });

        drawing.BlockRecords.Add(block);

        // Mirrored insert (XScale = -1) at (0, 0) -> x spans [-50, 0]
        drawing.Entities.Add(new Insert(block)
        {
            InsertPoint = new(0, 0, 0),
            XScale = -1,
            YScale = 1,
            ZScale = 1
        });

        // 2x2 arrayed insert at (200, 0) with spacing (100, 100) -> 4 copies * 2 shapes = 8 contours
        drawing.Entities.Add(new Insert(block)
        {
            InsertPoint = new(200, 0, 0),
            RowCount = 2,
            ColumnCount = 2,
            RowSpacing = 100,
            ColumnSpacing = 100
        });

        var result = interactive ? ExtractInteractive(drawing) : ExtractStrict(drawing);
        // 1 mirrored instance (2 shapes) + 4 arrayed instances (8 shapes) = 10 contours
        Assert.Equal(10, result.Document.Contours.Length);

        var expectedDArea = 40 * 20 + Math.PI * 10 * 10 / 2;
        var expectedSemiArea = Math.PI * 10 * 10 / 2;
        Assert.Equal(5, result.Document.Contours.Count(c => Math.Abs(c.Area - expectedDArea) < 0.5));
        Assert.Equal(5, result.Document.Contours.Count(c => Math.Abs(c.Area - expectedSemiArea) < 0.5));

        // Verify mirrored D-shape extends to negative X (~ -50 to 0)
        var mirroredD = Assert.Single(result.Document.Contours, c => c.Bounds.MaxX <= 1e-6 && Math.Abs(c.Area - expectedDArea) < 0.5);
        Assert.InRange(mirroredD.Bounds.MinX, -50.05, -49.95);
        Assert.InRange(mirroredD.Bounds.MaxX, -0.05, 0.05);

        // Verify array spans X up to 200 + 100 + 50 = 350 and Y up to 100 + 50 = 150
        Assert.InRange(result.Document.Contours.Max(c => c.Bounds.MaxX), 349.9, 350.1);
        Assert.InRange(result.Document.Contours.Max(c => c.Bounds.MaxY), 149.9, 150.1);
    }

    [Theory]
    [InlineData(1220, 2440)]
    [InlineData(2440, 1220)]
    [InlineData(1220, 2745)]
    [InlineData(1220, 2800)]
    [InlineData(1830, 2440)]
    [InlineData(2440, 1830)]
    [InlineData(1220, 1830)]
    public void StandardWoodworkingSheetSizesAutoRecognizeSinglePartSheet(double width, double height)
    {
        var drawing = Drawing();
        drawing.Entities.Add(LwRect(0, 0, width, height));
        drawing.Entities.Add(LwRect(100, 100, 300, 200));

        var doc = ExtractInteractive(drawing).Document;
        Assert.Equal(2, doc.Contours.Length);
        var sheet = Assert.Single(doc.Contours, c => c.IsOuterCandidate);
        Assert.Equal(width, sheet.Bounds.Width, 3);
        Assert.Equal(height, sheet.Bounds.Height, 3);
        Assert.False(doc.DefaultSelection[sheet.Id].Included);

        var part = Assert.Single(doc.Contours, c => !c.IsOuterCandidate);
        Assert.True(doc.DefaultSelection[part.Id].Included);

        var plan = ToolpathPlanner.Generate(new(doc, ConfigurationDefaults.Lnc(), doc.DefaultSelection));
        Assert.Single(plan.Toolpaths);
    }

    [Fact]
    public void IsSheetRectangleAcceptsLargeCoordSubMicronDriftAndRejectsOneMillimetreNotch()
    {
        var factory = new GeometryFactory();

        // Large-coordinate sheet (~1e6 mm) with 1e-5 mm corner drift
        const double ox = 1_000_000.0;
        const double oy = 1_000_000.0;
        var driftedPoly = factory.CreatePolygon([
            new(ox, oy),
            new(ox + 1220.0, oy + 1e-5),
            new(ox + 1220.0 - 1e-5, oy + 2440.0),
            new(ox + 1e-5, oy + 2440.0 - 1e-5),
            new(ox, oy)
        ]);
        var driftedSheet = new Contour("S_DRIFT", "SHEET", driftedPoly, true);
        Assert.True(ToolpathPlanner.IsSheetRectangle(driftedSheet));

        // 1220x2440 rectangle with a 1 mm x 1 mm corner notch
        var notchedPoly = factory.CreatePolygon([
            new(0, 0),
            new(1219, 0),
            new(1219, 1),
            new(1220, 1),
            new(1220, 2440),
            new(0, 2440),
            new(0, 0)
        ]);
        var notchedSheet = new Contour("S_NOTCH", "SHEET", notchedPoly, true);
        Assert.False(ToolpathPlanner.IsSheetRectangle(notchedSheet));
    }

    [Fact]
    public async Task WorkbenchSessionDefaultImporterUsesInteractiveRecoveryOnDirtyDxf()
    {
        var drawing = Drawing();
        drawing.Entities.Add(LwRect(0, 0, 1220, 2440));
        drawing.Entities.Add(LwRect(100, 100, 300, 200));
        drawing.Entities.Add(LwRect(500, 100, 300, 200));
        // Dirty crossing sketch on the same layer inside empty sheet space
        drawing.Entities.Add(new Line { StartPoint = new(100, 1000, 0), EndPoint = new(300, 1200, 0) });
        drawing.Entities.Add(new Line { StartPoint = new(100, 1200, 0), EndPoint = new(300, 1000, 0) });

        var dxfPath = Path.Combine(tempDir, "dirty-workshop.dxf");
        using (var writer = new DxfWriter(dxfPath, drawing, false))
            writer.Write();

        var store = new UserStore(Path.Combine(tempDir, "settings"));
        using var session = new WorkbenchSession(store);
        await session.LoadCadAsync(dxfPath);

        Assert.NotNull(session.Document);
        Assert.Equal(3, session.Document!.Contours.Length);
        Assert.Contains(session.Diagnostics, d => d.Code == "geometry.isolated_conflict" && d.RequiresConfirmation);

        await session.GenerateAsync();
        Assert.Equal(GenerationOutcome.Succeeded, session.GenerationOutcome);
        Assert.NotNull(session.Plan);
        Assert.Equal(2, session.Plan!.Toolpaths.Length);
    }

    [Fact]
    public void ExternalDwgSamplesVerifyStrictAndInteractiveWhenConfigured()
    {
        var raw = Environment.GetEnvironmentVariable("CAD2NC_VERIFY_DWG_PATHS");
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var paths = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var path in paths)
        {
            Assert.True(File.Exists(path), $"Configured DWG path does not exist: {path}");
            foreach (var (modeName, options) in new[] { ("Strict", new ImportOptions()), ("Interactive", ImportOptions.Interactive()) })
            {
                var importer = new CadImporter(options);
                var result = importer.Load(path);
                var doc = result.Document;
                var sheets = ToolpathPlanner.FindSheetCandidates(doc);
                output.WriteLine($"[{modeName}] {Path.GetFileName(path)}: Contours={doc.Contours.Length}, Outer={doc.Contours.Count(c => c.IsOuterCandidate)}, Inside={doc.Contours.Count(c => c.DefaultCutSide == CutSide.Inside)}, Sheets={sheets.Count}, Diagnostics={doc.Diagnostics.Length}");
                foreach (var s in sheets)
                    output.WriteLine($"  Sheet {s.Id}: layer={s.Layer} {s.Bounds.Width:F2}x{s.Bounds.Height:F2}");
                foreach (var d in doc.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Information || d.Code.StartsWith("geometry.", StringComparison.Ordinal)))
                    output.WriteLine($"  Diag [{d.Severity}] confirm={d.RequiresConfirmation} {d.Code}: {d.Message}");

                Assert.NotEmpty(doc.Contours);
                var config = ConfigurationDefaults.Lnc();
                if (sheets.Count >= 2)
                {
                    var batch = BatchNcGenerator.Generate(doc, config, doc.DefaultSelection);
                    output.WriteLine($"  Batch NC: succeeded={batch.Succeeded}, programs={batch.Programs.Length}, diagnostics={batch.Diagnostics.Length}");
                }
                else
                {
                    try
                    {
                        var plan = ToolpathPlanner.Generate(new(doc, config, doc.DefaultSelection));
                        output.WriteLine($"  Single Plan: toolpaths={plan.Toolpaths.Length}");
                    }
                    catch (ToolpathGenerationException ex)
                    {
                        output.WriteLine($"  Single Plan notice: {ex.Message}");
                    }
                }
            }
        }
    }
}
