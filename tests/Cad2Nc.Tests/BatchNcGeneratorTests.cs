using Cad2Nc.Core;

namespace Cad2Nc.Tests;

public sealed class BatchNcGeneratorTests
{
    [Fact]
    public void SplitsContoursIntoOneProgramPerMotherboard()
    {
        var document = PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("A", 10, 10, 20, 20),
            PlannerTests.Rectangle("S2", 200, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("B", 210, 10, 20, 20));

        var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc());

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Programs.Length);
        Assert.Equal(new[] { "S1", "S2" }, result.Programs.Select(p => p.SheetContourId));
        Assert.Equal(new[] { "A" }, result.Programs[0].Plan.Toolpaths.Select(p => p.ContourId));
        Assert.Equal(new[] { "B" }, result.Programs[1].Plan.Toolpaths.Select(p => p.ContourId));
        Assert.Equal(new Point2(0, 0), result.Programs[0].Plan.Origin);
        Assert.Equal(new Point2(200, 0), result.Programs[1].Plan.Origin);
        Assert.All(result.Programs, program =>
        {
            Assert.NotNull(program.Playback);
            Assert.Equal(program.Code, NcGenerator.Generate(program.Plan, ConfigurationDefaults.Lnc()));
            Assert.NotEmpty(program.Playback.Motions);
        });
    }

    [Fact]
    public void RejectsContourThatFallsIntoMultipleBoards()
    {
        var document = PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("S2", 50, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("PART", 60, 10, 20, 20));

        var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc());

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == "batch.ambiguous_contour");
        Assert.Empty(result.Programs);
    }

    [Fact]
    public void KeepsMultiplePartsOnOneBoardInOneProgram()
    {
        var document = PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("A", 10, 10, 20, 20),
            PlannerTests.Rectangle("B", 60, 60, 20, 20));

        var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc());

        Assert.True(result.Succeeded);
        var program = Assert.Single(result.Programs);
        Assert.Equal(new[] { "A", "B" }, program.Plan.Toolpaths.Select(p => p.ContourId));
    }

    [Fact]
    public void PositiveLeaveSkinIsPreservedInEveryBatchProgram()
    {
        var document = PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("A", 10, 10, 20, 20),
            PlannerTests.Rectangle("S2", 200, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("B", 210, 10, 20, 20));
        var config = ConfigurationDefaults.Lnc() with
        {
            Machining = ConfigurationDefaults.Lnc().Machining with { LeaveSkin = 1 }
        };

        var result = BatchNcGenerator.Generate(document, config);

        Assert.True(result.Succeeded);
        Assert.All(result.Programs, program =>
        {
            Assert.Equal(new[] { 1d, -.1d }, NcGenerator.DepthPasses(program.Plan.Config));
            Assert.Contains("PASS 1/2", program.Code);
            Assert.Contains("PASS 2/2", program.Code);
        });
    }

    [Fact]
    public void WriteRefusesPartialBatchWithErrors()
    {
        var document = PlannerTests.Document(PlannerTests.Rectangle("PART", 0, 0, 10, 10));
        var result = BatchNcGenerator.Generate(document, new());

        Assert.Throws<InvalidOperationException>(() => BatchNcGenerator.Write(Path.GetTempPath(), result));
    }

    [Fact]
    public void ReviewedDestinationsCannotEscapeOrOverwriteChangesAndRollbackEarlierFiles()
    {
        var batch = BatchNcGenerator.Generate(PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("A", 10, 10, 20, 20),
            PlannerTests.Rectangle("S2", 200, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("B", 210, 10, 20, 20)), ConfigurationDefaults.Lnc());
        var directory = Directory.CreateTempSubdirectory("cad2nc-review-");
        try
        {
            BatchExportManifest Review(string name) => new(directory.FullName, batch with
            {
                Programs = [batch.Programs[0], batch.Programs[1] with { SuggestedFileName = name }]
            });
            Assert.Throws<ArgumentException>(() => Review("../escape.nc"));
            Assert.Throws<ArgumentException>(() => Review("board.dxf"));
            Assert.Throws<InvalidOperationException>(() => Review(batch.Programs[0].SuggestedFileName.ToUpperInvariant()));

            var manifest = new BatchExportManifest(directory.FullName, batch);
            Assert.Equal(0, manifest.OverwriteCount);
            Assert.Equal(["S1", "S2"], manifest.Targets.Select(t => t.SheetId));
            Assert.All(manifest.Targets, target => Assert.Equal(1, target.RouteCount));
            var first = manifest.Targets[0].Path;
            var second = manifest.Targets[1].Path;
            File.WriteAllText(first, "original");
            var reviewed = new BatchExportManifest(directory.FullName, batch);
            Assert.Equal(1, reviewed.OverwriteCount);
            File.WriteAllText(second, "new file");
            Assert.Throws<IOException>(() => BatchNcGenerator.Write(reviewed));
            Assert.Equal("original", File.ReadAllText(first));
            Assert.Equal("new file", File.ReadAllText(second));
            Assert.Equal(2, directory.GetFiles().Length);

            var overwrite = new BatchExportManifest(directory.FullName, batch);
            File.AppendAllText(second, " updated");
            Assert.Throws<IOException>(() => BatchNcGenerator.Write(overwrite));
            Assert.Equal("new file updated", File.ReadAllText(second));
            Assert.Equal(2, BatchNcGenerator.Write(new BatchExportManifest(directory.FullName, batch)).Length);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void WritesStableNumberedFilesForSuccessfulBatch()
    {
        var document = PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("A", 10, 10, 20, 20),
            PlannerTests.Rectangle("S2", 200, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("B", 210, 10, 20, 20));
        var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc(), fileStem: "订单/测试");
        var directory = Path.Combine(Path.GetTempPath(), "cad2nc-batch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = BatchNcGenerator.Write(directory, result);
            Assert.Equal(new[] { "订单测试_01.nc", "订单测试_02.nc" }, paths.Select(Path.GetFileName));
            Assert.All(paths, path => Assert.True(File.Exists(path)));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void WorkholdingWarningIsReportedButDoesNotBlockBatchWrite()
    {
        var document = PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("A", 10, 10, 20, 20));
        var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc());

        Assert.True(result.Succeeded);
        var warning = Assert.Single(result.Diagnostics, d => d.Code == "plan.workholding_unmodeled");
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.False(warning.RequiresConfirmation);

        var directory = Path.Combine(Path.GetTempPath(), "cad2nc-batch-warning-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = BatchNcGenerator.Write(directory, result);
            Assert.Single(paths);
            Assert.True(File.Exists(paths[0]));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void WriteRollsBackCommittedFilesAndRestoresExistingTargetsOnMidBatchFailure()
    {
        var document = PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("A", 10, 10, 20, 20),
            PlannerTests.Rectangle("S2", 200, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("B", 210, 10, 20, 20));
        var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc(), fileStem: "atomic");
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Programs.Length);

        var directory = Path.Combine(Path.GetTempPath(), "cad2nc-batch-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var firstTarget = Path.Combine(directory, "atomic_01.nc");
            var secondTarget = Path.Combine(directory, "atomic_02.nc");
            File.WriteAllText(firstTarget, "EXISTING_BOARD_1");
            File.WriteAllText(secondTarget, "EXISTING_BOARD_2");

            var moves = 0;
            Assert.Throws<IOException>(() => BatchNcGenerator.WriteCore(directory, result, (src, dst) =>
            {
                if (++moves == 2) throw new IOException("Simulated failure moving second file.");
                File.Move(src, dst, overwrite: true);
            }));

            Assert.Equal("EXISTING_BOARD_1", File.ReadAllText(firstTarget));
            Assert.Equal("EXISTING_BOARD_2", File.ReadAllText(secondTarget));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            Assert.Empty(Directory.GetFiles(directory, "*.bak"));

            // Also verify rollback deletes a newly created first file when it did not previously exist.
            File.Delete(firstTarget);
            File.Delete(secondTarget);
            moves = 0;
            Assert.Throws<IOException>(() => BatchNcGenerator.WriteCore(directory, result, (src, dst) =>
            {
                if (++moves == 2) throw new IOException("Simulated failure moving second new file.");
                File.Move(src, dst, overwrite: true);
            }));

            Assert.False(File.Exists(firstTarget));
            Assert.False(File.Exists(secondTarget));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            Assert.Empty(Directory.GetFiles(directory, "*.bak"));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void WriteStagesAllTempFilesBeforeModifyingAnyTarget()
    {
        var document = PlannerTests.Document(
            PlannerTests.Rectangle("S1", 0, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("A", 10, 10, 20, 20),
            PlannerTests.Rectangle("S2", 200, 0, 100, 100, sheet: true),
            PlannerTests.Rectangle("B", 210, 10, 20, 20));
        var result = BatchNcGenerator.Generate(document, ConfigurationDefaults.Lnc(), fileStem: "stage");
        var corrupted = result with
        {
            Programs = [result.Programs[0], result.Programs[1] with { Code = "G00 X0\n中文非法字符\nM30\n" }]
        };

        var directory = Path.Combine(Path.GetTempPath(), "cad2nc-batch-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var firstTarget = Path.Combine(directory, "stage_01.nc");
            File.WriteAllText(firstTarget, "ORIGINAL_1");

            Assert.Throws<System.Text.EncoderFallbackException>(() => BatchNcGenerator.Write(directory, corrupted));

            Assert.Equal("ORIGINAL_1", File.ReadAllText(firstTarget));
            Assert.False(File.Exists(Path.Combine(directory, "stage_02.nc")));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            Assert.Empty(Directory.GetFiles(directory, "*.bak"));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
