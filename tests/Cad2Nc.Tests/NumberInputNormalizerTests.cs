using Cad2Nc.Application;

namespace Cad2Nc.Tests;

public sealed class NumberInputNormalizerTests
{
    [Theory]
    [InlineData(0.1, 0.1)]
    [InlineData(0.1 + 0.1, 0.2)]
    [InlineData(0.1 + 0.1 + 0.1, 0.3)]
    [InlineData(0.15, 0.2)]
    [InlineData(1.04, 1.0)]
    [InlineData(1.05, 1.1)]
    [InlineData(-0.05, 0.0)]
    public void LeaveSkinUsesOneDecimalAndClampsNegative(double input, double expected)
    {
        Assert.Equal(expected, NumberInputNormalizer.Normalize("LeaveSkin", input), precision: 10);
    }

    [Theory]
    [InlineData("zh-CN", "-0,1")]
    [InlineData("en-US", "1,7")]
    [InlineData("zh-CN", "17,5")]
    [InlineData("fr-FR", "1,23,4")]
    [InlineData("de-DE", "1.2.3,45")]
    [InlineData("en-US", "12,34.50")]
    [InlineData("en-US", "1,,200.5")]
    [InlineData("en-US", "1,000")]
    public void MalformedOrAmbiguousGroupingCannotChangeMagnitude(string locale, string input)
    {
        Assert.True(double.IsNaN(NumberInputNormalizer.ParseText(input, System.Globalization.CultureInfo.GetCultureInfo(locale))));
    }

    [Theory]
    [InlineData("de-DE", "-0,1", -0.1)]
    [InlineData("fr-FR", "-0.1", -0.1)]
    [InlineData("zh-CN", "1,200.5", 1200.5)]
    [InlineData("de-DE", "1.234,56", 1234.56)]
    [InlineData("en-US", "-1,200,000.5", -1200000.5)]
    public void LocalDecimalsAndCompleteGroupsRoundTrip(string locale, string input, double expected)
    {
        Assert.Equal(expected, NumberInputNormalizer.ParseText(input, System.Globalization.CultureInfo.GetCultureInfo(locale)));
    }

    [Fact]
    public void InvalidAndOtherFieldsAreNotSilentlyChanged()
    {
        Assert.True(double.IsNaN(NumberInputNormalizer.Normalize("LeaveSkin", double.NaN)));
        Assert.Equal(0.123, NumberInputNormalizer.Normalize("CuttingDepth", 0.123), precision: 10);
    }
}
