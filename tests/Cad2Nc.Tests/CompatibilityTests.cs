using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Types.Units;
using Cad2Nc.Application;
using Cad2Nc.Core;
using VersionId = ACadSharp.ACadVersion;

namespace Cad2Nc.Tests;

public sealed class CompatibilityTests
{
    [Theory]
    [InlineData(VersionId.AC1015, "dxf")]
    [InlineData(VersionId.AC1018, "dxf")]
    [InlineData(VersionId.AC1021, "dxf")]
    [InlineData(VersionId.AC1024, "dxf")]
    [InlineData(VersionId.AC1027, "dxf")]
    [InlineData(VersionId.AC1032, "dxf")]
    [InlineData(VersionId.AC1015, "dwg")]
    [InlineData(VersionId.AC1018, "dwg")]
    [InlineData(VersionId.AC1024, "dwg")]
    [InlineData(VersionId.AC1027, "dwg")]
    [InlineData(VersionId.AC1032, "dwg")]
    public void GeneratedDrawingsReadInBothModesWithMatchingGeometry(VersionId version, string extension)
    {
        var drawing = new ACadSharp.CadDocument(version);
        drawing.Header.InsUnits = UnitsType.Millimeters;
        void Rect(int x, int y, int width, int height)
        {
            var polyline = new LwPolyline { IsClosed = true };
            polyline.Vertices.AddRange([new(x, y), new(x + width, y), new(x + width, y + height), new(x, y + height)]);
            drawing.Entities.Add(polyline);
        }
        Rect(0, 0, 1220, 2440);
        for (var i = 0; i < 5; i++) Rect(20 + 200 * i, 20, 150, 100);
        var directory = Directory.CreateTempSubdirectory("cad2nc-compat-");
        try
        {
            var file = Path.Combine(directory.FullName, $"中文 图纸 {version}.{extension}");
            if (extension == "dwg") { using var writer = new DwgWriter(file, drawing); writer.Write(); }
            else { using var writer = new DxfWriter(file, drawing, false); writer.Write(); }

            var strict = new CadImporter().Load(file);
            var interactive = new CadImporter(ImportOptions.Interactive()).Load(file);
            Assert.Equal(6, strict.Document.Contours.Length);
            Assert.Equal(strict.Document.Contours.Select(c => c.Fingerprint), interactive.Document.Contours.Select(c => c.Fingerprint));
            Assert.Equal("strict", strict.Summary!.Policy);
            Assert.Equal("interactive", interactive.Summary!.Policy);
            Assert.Equal(4, strict.Summary.SourceUnitCode);
            Assert.Equal(0.01, strict.Summary.SheetSizeToleranceMm);
            Assert.Equal(0.1, interactive.Summary.SheetSizeToleranceMm);
            Assert.Equal("enclosing_rectangle", Assert.Single(strict.Summary.Sheets).Reason);
            Assert.Equal(Assert.Single(strict.Summary.Sheets), Assert.Single(interactive.Summary.Sheets));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(230, 160, 4, 8, 220, 144)]
    [InlineData(150, 230, 3, 6, 145, 216)]
    [InlineData(816, 1056, 10, 10, 800, 1036)]
    [InlineData(220, 155, -5, -7, 240, 180)]
    public void LabelStaysInsideImageablePageAndPreservesAspectRatio(
        int pageWidth, int pageHeight, int x, int y, int width, int height)
    {
        var layout = BoardLabelLayout.Fit(pageWidth, pageHeight, x, y, width, height);
        Assert.InRange(layout.Width, 1, BoardLabelLayout.LabelWidth);
        Assert.Equal(1.5, layout.Width / layout.Height, 10);
        Assert.True(layout.X >= Math.Max(0, x) && layout.Y >= Math.Max(0, y));
        Assert.True(layout.X + layout.Width <= Math.Min(pageWidth, x + width) + 1e-8);
        Assert.True(layout.Y + layout.Height <= Math.Min(pageHeight, y + height) + 1e-8);
    }

    [Fact]
    public void ThermalQrUsesWholeDotsAfterFittingThePrintableArea()
    {
        const double w = BoardLabelLayout.LabelWidth, h = BoardLabelLayout.LabelHeight;
        foreach (var dpi in new uint[] { 203, 300 })
        foreach (var modules in new[] { 69, 73, 77 })
        foreach (var marginMm in new[] { 0, 1, 2 })
        {
            var margin = marginMm * 96 / 25.4;
            var page = BoardLabelLayout.Fit(w, h, margin, margin, w - 2 * margin, h - 2 * margin);
            var side = page.QrSide(modules, dpi, dpi);
            var dotsPerModule = side * page.Width / w * dpi / 96 / modules;
            Assert.InRange(side, 1, BoardLabelLayout.QrColumnWidth);
            Assert.True(dotsPerModule >= 2 - 1e-9);
            Assert.Equal(Math.Round(dotsPerModule), dotsPerModule, 8);
        }
    }

    [Fact]
    public void EnlargedLabelPreviewUsesWholeScreenPixelsPerQrModule()
    {
        const double w = BoardLabelLayout.LabelWidth, h = BoardLabelLayout.LabelHeight;
        var preview = new BoardLabelLayout(0, 0, 2 * w, 2 * h);
        foreach (var dpi in new uint[] { 96, 120, 144, 192 })
        foreach (var modules in new[] { 69, 73, 77 })
        {
            var side = preview.QrSide(modules, dpi, dpi);
            var pixelsPerModule = side * 2 * dpi / 96 / modules;
            Assert.InRange(side, 1, BoardLabelLayout.QrColumnWidth);
            Assert.True(pixelsPerModule >= 2 - 1e-9);
            Assert.Equal(Math.Round(pixelsPerModule), pixelsPerModule, 8);
        }
    }

    [Fact]
    public void ThermalQrFallsBackForUnknownDpiOrVeryDenseData()
    {
        var page = BoardLabelLayout.Fit(230, 160, 4, 8, 220, 144);
        Assert.Equal(BoardLabelLayout.QrColumnWidth, page.QrSide(69, 0, 300));
        Assert.Equal(BoardLabelLayout.QrColumnWidth, page.QrSide(185, 203, 203));
        Assert.Equal(page.QrSide(69, 203, 203), page.QrSide(69, 300, 203));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.QrSide(0, 203, 203));
    }

    [Fact]
    public void PlanningLimitUsesActualBoardMembershipAndIgnoresBatchStock()
    {
        var contours = new List<Contour>
        {
            PlannerTests.Rectangle("S1", 0, 0, 1220, 2440, sheet: true),
            PlannerTests.Rectangle("S2", 2000, 0, 1220, 2440, sheet: true),
            PlannerTests.Rectangle("B", 2100, 100, 10, 10)
        };
        for (var i = 0; i < 2001; i++)
            contours.Add(PlannerTests.Rectangle($"A{i}", 10 + 20 * (i % 50), 10 + 20 * (i / 50), 10, 10));
        var drawing = PlannerTests.Document([.. contours]);
        var capacity = new PlanningCapacity(drawing);
        var choices = drawing.DefaultSelection.SetItem("S1", new(true));
        var full = capacity.Count(choices);
        Assert.True(full[0].ExceedsLimit);
        Assert.Equal(2001, full[0].Count);
        Assert.Equal(1, full[1].Count);
        var reduced = choices.SetItem("A0", new(false));
        Assert.False(capacity.Count(reduced)[0].ExceedsLimit);
        Assert.Equal(1999, capacity.Count(reduced.SetItem("A1", new(false)))[0].Count);
        Assert.Throws<OperationCanceledException>(() => new PlanningCapacity(drawing, new CancellationToken(true)));
    }

    [Fact]
    public void MissingPrintableAreaCannotProduceBlankLabels()
    {
        Assert.Throws<ArgumentException>(() => BoardLabelLayout.Fit(240, 150, 0, 0, 0, 150));
        Assert.Throws<ArgumentException>(() => BoardLabelLayout.Fit(240, 150, double.NaN, 0, 240, 150));
    }
}
