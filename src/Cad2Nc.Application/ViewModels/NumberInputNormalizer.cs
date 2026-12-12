using System.Globalization;

namespace Cad2Nc.Application;

/// <summary>
/// Locale-resilient numeric text parser and field normalizer shared by the ViewModel layer.
/// Preserves decimal-dot fallback under comma-decimal locales.
/// </summary>
public static class NumberInputNormalizer
{
    public static double Normalize(string field, double value)
    {
        if (!double.IsFinite(value) || field != nameof(Core.MachiningConfig.LeaveSkin)) return value;
        return Math.Max(0, Math.Round(value, 1, MidpointRounding.AwayFromZero));
    }

    public static double ParseText(string? text, CultureInfo? culture = null)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return double.NaN;
        culture ??= CultureInfo.CurrentCulture;
        if (double.TryParse(trimmed, NumberStyles.Float, culture, out var parsed) && double.IsFinite(parsed))
            return parsed;
        if (!ReferenceEquals(culture, CultureInfo.InvariantCulture) &&
            double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var invariant) &&
            double.IsFinite(invariant))
            return invariant;
        // AllowThousands itself accepts arbitrary groups (e.g. "-0,1" becomes -1).
        // A grouped input must be unambiguous and every group must have the local width.
        return TryGrouped(trimmed, culture.NumberFormat, out var value)
            || TryGrouped(trimmed, NumberFormatInfo.InvariantInfo, out value) ? value : double.NaN;
    }

    private static bool TryGrouped(string text, NumberFormatInfo format, out double value)
    {
        value = double.NaN;
        var separator = format.NumberGroupSeparator;
        var point = text.IndexOf(format.NumberDecimalSeparator, StringComparison.Ordinal);
        if (point <= 0 || separator.Length == 0 || format.NumberGroupSizes.Length == 0) return false;
        var integer = text[..point];
        if (integer.StartsWith(format.NegativeSign, StringComparison.Ordinal))
            integer = integer[format.NegativeSign.Length..];
        else if (integer.StartsWith(format.PositiveSign, StringComparison.Ordinal))
            integer = integer[format.PositiveSign.Length..];
        var groups = integer.Split(separator, StringSplitOptions.None);
        if (groups.Length < 2) return false;
        var sizes = format.NumberGroupSizes;
        for (int i = groups.Length - 1, index = 0; i >= 0; i--, index++)
        {
            var group = groups[i];
            var size = sizes[Math.Min(index, sizes.Length - 1)];
            if (group.Length == 0 || !group.All(char.IsAsciiDigit)) return false;
            if (i == 0 ? size > 0 && group.Length > size : group.Length != size) return false;
        }
        return double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, format, out value)
            && double.IsFinite(value);
    }

    public static int CountCodeLines(string? code)
    {
        if (string.IsNullOrEmpty(code)) return 0;
        var count = 0;
        var index = 0;
        while (index < code.Length)
        {
            var next = code.IndexOf('\n', index);
            if (next < 0)
            {
                count++;
                break;
            }
            count++;
            index = next + 1;
        }
        return count;
    }

    public static string FormatGridLabel(double value)
    {
        if (!double.IsFinite(value)) return "0";
        var rounded = Math.Round(value, 3, MidpointRounding.AwayFromZero);
        if (rounded == 0) rounded = 0;
        return rounded.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
