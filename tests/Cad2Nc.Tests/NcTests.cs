using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cad2Nc.Core;

namespace Cad2Nc.Tests;

public sealed class NcTests
{
    private static ToolpathPlan Plan(ConversionConfig? config = null)
    {
        var contour = new Contour("C1", "中文切割层", PlannerTests.Polygon((0, 0), (10, 0), (10, 5), (0, 5)));
        return ToolpathPlanner.Generate(PlannerTests.Request(PlannerTests.Document(contour), config));
    }

    [Fact]
    public void DefaultOutputUsesMetricAbsoluteFanucAndSoftwareCompensation()
    {
        var code = NcGenerator.Generate(Plan());
        Assert.StartsWith("%\nO0001\n", code);
        Assert.Contains("G21 G17 G90 G94\n", code);
        Assert.Contains("G40 G49 G80\n", code);
        Assert.Contains("G54\nM05\nT2 M06\n", code);
        Assert.Contains("G00 G43 H2 Z5.000\n", code);
        Assert.Contains("S18000 M03\n", code);
        Assert.Contains("G01 Z-0.100 F1000\n", code);
        Assert.Contains("F10000\n", code);
        Assert.DoesNotContain("G41", code);
        Assert.DoesNotContain("G42", code);
        Assert.EndsWith("M05\nG49\nM30\n%\n", code);
        Assert.DoesNotContain('\r', code);
        Assert.All(code, c => Assert.True(c < 128));
        Assert.All(code.Split('\n'), line => Assert.True(line.Length <= NcGenerator.MaxBlockLength));
    }

    [Fact]
    public void DeepCutSplitsIntoExactDepthsWithRetractsBeforeAndAfterEveryPass()
    {
        var config = new ConversionConfig { Machining = new() { CuttingDepth = -18.5, MaxStepDown = 3 } };
        var code = NcGenerator.Generate(Plan(config));
        var depths = Regex.Matches(code, @"G01 Z(-?\d+\.\d{3}) F1000")
            .Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal([-3d, -6d, -9d, -12d, -15d, -18d, -18.5d], depths);
        Assert.Equal(depths.Length * 2, Regex.Matches(code, @"G00 Z5\.000").Count);
    }

    [Theory]
    [InlineData(-6, 3, 2)]
    [InlineData(-0.3, 0.1, 3)]
    [InlineData(-18.5, 3, 7)]
    [InlineData(-0.001, 3, 1)]
    public void DepthPassesHaveNoDuplicateFinalLayer(double finalDepth, double step, int count)
    {
        var depths = NcGenerator.DepthPasses(new ConversionConfig { Machining = new() { CuttingDepth = finalDepth, MaxStepDown = step } });
        Assert.Equal(count, depths.Count);
        Assert.Equal(finalDepth, depths[^1]);
        Assert.Equal(count, depths.Distinct().Count());
        Assert.All(depths, depth => Assert.True(depth < 0 && depth >= finalDepth));
    }

    [Fact]
    public void SpindleDirectionProgramToolAndOffsetsAreTakenFromConfig()
    {
        var config = new ConversionConfig
        {
            Tool = new() { ToolNumber = 7, LengthOffset = 8, SpindleDirection = SpindleDirection.Counterclockwise },
            Machining = new() { SpindleSpeed = 12000, PlungeFeed = 125.125, CuttingFeed = 500.5 },
        };
        var code = NcGenerator.Generate(Plan(config), programNumber: 42);
        Assert.Contains("O0042\n", code);
        Assert.Contains("T7 M06\nS12000 M04\nG00 G43 H8 Z5.000", code);
        Assert.Contains("F125.125", code);
        Assert.Contains("F500.5", code);
    }

    [Fact]
    public void OutputNeverUsesCurrentCultureDecimalSeparators()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var code = NcGenerator.Generate(Plan(new() { Machining = new() { CuttingFeed = 1234.5 } }));
            Assert.Contains("F1234.5", code);
            Assert.Contains("Z-0.100", code);
            Assert.DoesNotContain("1234,5", code);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void EmptyPlanCannotGenerateCode()
    {
        var plan = Plan() with { Toolpaths = [] };
        Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10000)]
    public void InvalidProgramNumberIsRejected(int number) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => NcGenerator.Generate(Plan(), programNumber: number));

    [Theory]
    [InlineData(double.NaN, 1)]
    [InlineData(-1, double.PositiveInfinity)]
    [InlineData(0, 1)]
    [InlineData(-1, 0)]
    [InlineData(-10, 0.001)]
    public void UnsafeOrExcessiveDepthPassesAreRejectedBeforeAllocation(double depth, double step) =>
        Assert.Throws<ArgumentException>(() => NcGenerator.DepthPasses(new ConversionConfig { Machining = new() { CuttingDepth = depth, MaxStepDown = step } }));

    [Fact]
    public void MotionBudgetIsCheckedBeforeAllocatingNC()
    {
        var config = new ConversionConfig { Machining = new() { CuttingDepth = -1, MaxStepDown = 0.001 } };
        var points = Enumerable.Range(0, 601).Select(i => new Point2(i % 2, i % 3)).Append(new(0, 0)).ToImmutableArray();
        var route = new Toolpath("MANY", "CUT", points, 2, CutDirection.Counterclockwise);
        var plan = Plan(config) with { Toolpaths = [route] };
        var error = Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan));
        Assert.Contains("500000", error.Message);
    }

    [Fact]
    public void MetadataCannotInjectBlocksOrCloseAComment()
    {
        var plan = Plan();
        var route = plan.Toolpaths[0] with { ContourId = "C1\nM30\n%", Layer = "L1\r\nG00 Z-999\0） G01 X0 （" };
        var code = NcGenerator.Generate(plan with { Toolpaths = [route] });
        Assert.Single(Regex.Matches(code, "\nM30\n"));
        Assert.DoesNotContain("\nG00 Z-999", code);
        var comment = Assert.Single(code.Split('\n'), line => line.StartsWith("(PATH"));
        Assert.Equal(1, comment.Count(c => c == '('));
        Assert.Equal(1, comment.Count(c => c == ')'));
        Assert.EndsWith(")", comment);
        Assert.DoesNotContain('%', comment);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(2000000)]
    public void NonfiniteOrOversizedCoordinatesAreRejected(double value)
    {
        var plan = Plan();
        var route = new Toolpath("BAD", "CUT", [new(0, 0), new(value, 0), new(0, 10), new(0, 0)], 0, CutDirection.Counterclockwise);
        Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan with { Toolpaths = [route] }));
    }

    [Fact]
    public void ForgedOpenRouteCannotBeEmitted()
    {
        var plan = Plan();
        var route = plan.Toolpaths[0] with { Points = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)] };
        Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan with { Toolpaths = [route] }));
    }

    [Fact]
    public void APlanCannotBeUsedWithDifferentGeometricParameters()
    {
        var plan = Plan();
        Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan, new() { Tool = new() { Diameter = 10 } }));
        Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan, new() { Machining = new() { EdgeAllowance = 2 } }));
        Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan, new() { Machining = new() { CutDirection = CutDirection.Clockwise } }));
    }

    [Fact]
    public void UnsafeFeedIsRejected()
    {
        var plan = Plan();
        Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan, new() { Machining = new() { CuttingFeed = 0.0001 } }));
        Assert.Throws<ArgumentException>(() => NcGenerator.Generate(plan, new() { Machining = new() { PlungeFeed = double.NaN } }));
    }

    [Fact]
    public void ExportIsCompleteAsciiAndSupportsUnicodeFilePaths()
    {
        using var folder = new TemporaryFolder();
        var output = Path.Combine(folder.Path, "刀路.nc");
        var plan = Plan();
        Assert.Equal(Path.GetFullPath(output), NcGenerator.Write(output, plan));
        var bytes = File.ReadAllBytes(output);
        Assert.All(bytes, value => Assert.True(value < 128));
        Assert.Equal(NcGenerator.Generate(plan), Encoding.ASCII.GetString(bytes));
        Assert.Empty(Directory.GetFiles(folder.Path, "*.tmp"));
    }

    [Fact]
    public void InvalidPlanCannotOverwriteExistingOutput()
    {
        using var folder = new TemporaryFolder();
        var output = Path.Combine(folder.Path, "preserve.nc");
        File.WriteAllText(output, "existing complete program");
        Assert.Throws<ArgumentException>(() => NcGenerator.Write(output, Plan() with { Toolpaths = [] }));
        Assert.Equal("existing complete program", File.ReadAllText(output));
    }

    [Theory]
    [InlineData("source.DWG")]
    [InlineData("source.dxf")]
    public void ExportCannotOverwriteCAD(string filename)
    {
        using var folder = new TemporaryFolder();
        var output = Path.Combine(folder.Path, filename);
        File.WriteAllText(output, "CAD input");
        Assert.Throws<ArgumentException>(() => NcGenerator.Write(output, Plan()));
        Assert.Equal("CAD input", File.ReadAllText(output));
    }

    [Fact]
    public void ExportCannotOverwriteAnExtensionlessSource()
    {
        using var folder = new TemporaryFolder();
        var source = Path.Combine(folder.Path, "source");
        File.WriteAllText(source, "CAD input");
        var plan = Plan();
        plan = plan with { Request = plan.Request with { Document = plan.Request.Document with { SourcePath = source } } };
        Assert.Throws<ArgumentException>(() => NcGenerator.Write(source, plan));
        Assert.Equal("CAD input", File.ReadAllText(source));
    }

    [Fact]
    public void AtomicWriteFailurePreservesOldFileAndRemovesItsTemporaryFile()
    {
        using var folder = new TemporaryFolder();
        var output = Path.Combine(folder.Path, "existing.txt");
        File.WriteAllText(output, "original");
        var strictAscii = Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        Assert.Throws<EncoderFallbackException>(() => AtomicFile.WriteText(output, "中文", strictAscii));
        Assert.Equal("original", File.ReadAllText(output));
        Assert.Empty(Directory.GetFiles(folder.Path, "*.tmp"));
        AtomicFile.WriteText(output, "replacement", strictAscii);
        Assert.Equal("replacement", File.ReadAllText(output));
    }

    [Fact]
    public void PostProcessorFactoryResolvesControllerSpecificImplementations()
    {
        var fanuc = NcPostProcessorFactory.Create(MachineProfile.LegacyFanuc);
        var lnc = NcPostProcessorFactory.Create(MachineProfile.LncRouter);

        Assert.IsType<FanucPostProcessor>(fanuc);
        Assert.IsType<LncPostProcessor>(lnc);
        Assert.Equal(MachineProfile.LegacyFanuc, fanuc.Profile);
        Assert.Equal(MachineProfile.LncRouter, lnc.Profile);
        Assert.Throws<ArgumentOutOfRangeException>(() => NcPostProcessorFactory.Create((MachineProfile)999));
    }

    [Fact]
    public void ValidationFailsIfAnyControllerBlockOrMotionIsChanged()
    {
        var plan = Plan(new ConversionConfig());
        var emitted = NcGenerator.GenerateProgram(plan);
        var badBlock = emitted with { MachineCode = emitted.MachineCode.Replace("G54", "G55") };
        Assert.Throws<InvalidDataException>(() => new NcProgramResult(plan, badBlock, default));
        var motion = emitted.Playback.Motions[0];
        var corrupt = new NcPlaybackProgram(emitted.Playback.Motions.SetItem(0, motion with { LineIndex = 0 }),
            emitted.Playback.InitialPosition);
        Assert.Throws<InvalidDataException>(() => new NcProgramResult(plan, emitted with { Playback = corrupt }, default));
    }

    [Fact]
    public void LncPostProcessorGenerateProgramEmitsCommentFreeMachineCodeAndDirectPlayback()
    {
        var config = ConfigurationDefaults.Lnc() with
        {
            Machining = ConfigurationDefaults.Lnc().Machining with { LeaveSkin = 1 }
        };
        var doc = PlannerTests.Document(
            PlannerTests.Rectangle("SHEET", 0, 0, 1220, 2440, sheet: true),
            PlannerTests.Rectangle("PART_A", 100, 100, 80, 60),
            PlannerTests.Rectangle("PART_B", 300, 100, 80, 60));
        var plan = ToolpathPlanner.Generate(new(doc, config, doc.DefaultSelection));

        var generated = LncPostProcessor.Instance.GenerateProgram(plan, config, windowsLineEndings: true);
        var parsed = NcPlaybackParser.ParseGenerated(generated.Code, config);

        Assert.DoesNotContain('(', generated.MachineCode);
        Assert.DoesNotContain(')', generated.MachineCode);
        Assert.Equal(NcGenerator.FormatForMachine(generated.Code, config, windowsLineEndings: true), generated.MachineCode);
        Assert.Equal(parsed.InitialPosition, generated.Playback.InitialPosition);
        Assert.Equal(parsed.WorkCoordinateSystem, generated.Playback.WorkCoordinateSystem);
        Assert.Equal(parsed.Bounds, generated.Playback.Bounds);
        Assert.Equal(parsed.Motions.Length, generated.Playback.Motions.Length);
        Assert.Equal(parsed.DurationSeconds, generated.Playback.DurationSeconds, 10);

        var machineLines = generated.MachineCode.Split("\r\n");
        for (var i = 0; i < parsed.Motions.Length; i++)
        {
            var expected = parsed.Motions[i];
            var actual = generated.Playback.Motions[i];
            Assert.Equal(expected.Start, actual.Start);
            Assert.Equal(expected.End, actual.End);
            Assert.Equal(expected.Kind, actual.Kind);
            Assert.Equal(expected.FeedRate, actual.FeedRate);
            Assert.Equal(expected.PathNumber, actual.PathNumber);
            Assert.Equal(expected.PassNumber, actual.PassNumber);
            Assert.Equal(expected.PassCount, actual.PassCount);
            Assert.Equal(expected.PathLabel, actual.PathLabel);
            Assert.Equal(expected.OperationNumber, actual.OperationNumber);
            Assert.Equal(expected.OperationCount, actual.OperationCount);
            Assert.Equal(expected.StartSeconds, actual.StartSeconds, 10);
            Assert.Equal(expected.DurationSeconds, actual.DurationSeconds, 10);
            Assert.InRange(actual.LineIndex, 0, machineLines.Length - 1);
            Assert.False(string.IsNullOrWhiteSpace(machineLines[actual.LineIndex]));
        }
    }

    [Fact]
    public void FanucPostProcessorGenerateProgramMatchesParsedPlaybackAndLines()
    {
        var config = new ConversionConfig
        {
            Machining = new() { CuttingDepth = -4.5, MaxStepDown = 2, EntryMode = EntryMode.Vertical },
            Machine = new() { ParkAtEnd = true, ParkX = 10, ParkY = 20, ParkZ = 30 }
        };
        var plan = Plan(config);

        var generated = FanucPostProcessor.Instance.GenerateProgram(plan, config);
        var parsed = NcPlaybackParser.ParseGenerated(generated.Code, config);

        Assert.Equal(generated.Code, generated.MachineCode);
        Assert.Equal(parsed.InitialPosition, generated.Playback.InitialPosition);
        Assert.Equal(parsed.Motions.Length, generated.Playback.Motions.Length);
        Assert.Equal(parsed.DurationSeconds, generated.Playback.DurationSeconds, 10);
        for (var i = 0; i < parsed.Motions.Length; i++)
        {
            Assert.Equal(parsed.Motions[i].Start, generated.Playback.Motions[i].Start);
            Assert.Equal(parsed.Motions[i].End, generated.Playback.Motions[i].End);
            Assert.Equal(parsed.Motions[i].LineIndex, generated.Playback.Motions[i].LineIndex);
            Assert.Equal(parsed.Motions[i].OperationNumber, generated.Playback.Motions[i].OperationNumber);
            Assert.Equal(parsed.Motions[i].OperationCount, generated.Playback.Motions[i].OperationCount);
        }
    }

    [Theory]
    [InlineData(EntryMode.Vertical)]
    [InlineData(EntryMode.Ramp)]
    public void AxisQuantizationUsesAwayFromZeroConsistentlyForVerticalAndRamp(EntryMode entryMode)
    {
        var config = ConfigurationDefaults.Lnc() with
        {
            OriginMode = OriginMode.ToolpathMinimum,
            Machining = ConfigurationDefaults.Lnc().Machining with
            {
                EntryMode = entryMode,
                RampLength = 10,
                PrioritizePartStability = false
            }
        };
        var basePlan = Plan(config);
        // 0.0025 and 10.0025 are exact half-way midpoints at 0.001 mm resolution:
        // IEEE ToEven would round 0.0025 -> 0.002, whereas AwayFromZero rounds 0.0025 -> 0.003.
        var route = new Toolpath("MID", "CUT",
            [new(0.0025, 0.0025), new(20.0025, 0.0025), new(20.0025, 20.0025), new(0.0025, 20.0025), new(0.0025, 0.0025)],
            2, config.Machining.CutDirection);
        var plan = basePlan with { Toolpaths = [route] };

        Assert.Equal(0.003, RouteGeometryHelper.Quantize(0.0025));
        Assert.Equal(20.003, RouteGeometryHelper.Quantize(20.0025));

        var code = NcGenerator.Generate(plan, config);
        Assert.Contains("X0.003 Y0.003", code);
        Assert.Contains("X20.003 Y0.003", code);
        Assert.DoesNotContain("X0.002", code);
        Assert.DoesNotContain("X20.002", code);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cad2nc-test-" + Guid.NewGuid().ToString("N"));
        public TemporaryFolder() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
