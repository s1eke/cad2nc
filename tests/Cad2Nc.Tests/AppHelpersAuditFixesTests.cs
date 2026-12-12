using System.Globalization;
using Cad2Nc.App;
using Cad2Nc.Application;

namespace Cad2Nc.Tests;

public sealed class AppHelpersAuditFixesTests
{
    [Fact]
    public void NegativeZeroFormatsAsUnsignedZero() =>
        Assert.Equal("0", NumberInputNormalizer.FormatGridLabel(BitConverter.Int64BitsToDouble(long.MinValue)));

    [Theory]
    [InlineData("12.5", 12.5)]
    [InlineData(" -0.1 ", -0.1)]
    [InlineData("18000", 18000)]
    [InlineData("1,200.5", 1200.5)]
    public void ParseTextParsesValidFiniteNumbers(string text, double expected)
    {
        Assert.Equal(expected, NumberInputNormalizer.ParseText(text, CultureInfo.InvariantCulture), precision: 10);
    }

    [Fact]
    public void ParseTextFallsBackToInvariantCultureWhenDecimalDotIsUsed()
    {
        var commaCulture = CultureInfo.GetCultureInfo("de-DE");
        Assert.Equal(12.5, NumberInputNormalizer.ParseText("12,5", commaCulture), precision: 10);
        Assert.Equal(12.5, NumberInputNormalizer.ParseText("12.5", commaCulture), precision: 10);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void ParseTextReturnsNaNForEmptyInvalidOrNonFiniteInput(string? text)
    {
        Assert.True(double.IsNaN(NumberInputNormalizer.ParseText(text, CultureInfo.InvariantCulture)));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("M30", 1)]
    [InlineData("G54\r\nT2\r\nM30", 3)]
    [InlineData("G54\r\nT2\r\nM30\r\n", 3)]
    [InlineData("G54\nT2\nM30\n", 3)]
    public void CountCodeLinesMatchesActualExportedLines(string? code, int expected)
    {
        Assert.Equal(expected, NumberInputNormalizer.CountCodeLines(code));
    }

    [Theory]
    [InlineData(0.0, "0")]
    [InlineData(-1e-16, "0")]
    [InlineData(-0.0001, "0")]
    [InlineData(12.3, "12.3")]
    [InlineData(-12.3456, "-12.346")]
    [InlineData(double.NaN, "0")]
    [InlineData(double.PositiveInfinity, "0")]
    public void FormatGridLabelUsesInvariantCultureAndNeverEmitsNegativeZero(double value, string expected)
    {
        Assert.Equal(expected, NumberInputNormalizer.FormatGridLabel(value));
    }

    [Theory]
    [InlineData(1440, 172, 660)]
    [InlineData(960, 172, 540)]
    [InlineData(900, 172, 540)]
    [InlineData(899, 172, 540)]
    [InlineData(700, 172, 420)]
    [InlineData(480, 172, 260)]
    [InlineData(240, 172, 20)]
    [InlineData(100, 172, 0)]
    [InlineData(0, 172, 0)]
    [InlineData(double.NaN, 172, 0)]
    public void ComputeHeaderCommandWidthNeverThrowsOrOverflowsNarrowWindows(double windowWidth, double reservedWidth, double expected)
    {
        Assert.Equal(expected, TitleBarRegionGeometry.ComputeHeaderCommandWidth(windowWidth, reservedWidth), precision: 10);
    }
}
