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
        if (double.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, culture, out var grouped) && double.IsFinite(grouped))
            return grouped;
        if (!ReferenceEquals(culture, CultureInfo.InvariantCulture) &&
            double.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var invariantGrouped) &&
            double.IsFinite(invariantGrouped))
            return invariantGrouped;
        return double.NaN;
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
