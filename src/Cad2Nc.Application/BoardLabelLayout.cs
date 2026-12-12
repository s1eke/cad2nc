namespace Cad2Nc.Application;

/// <summary>Fit a physical 60 × 40 mm label inside the driver's imageable area in DIPs.</summary>
public readonly record struct BoardLabelLayout(double X, double Y, double Width, double Height)
{
    public const double LabelWidth = 60 / 25.4 * 96;
    public const double LabelHeight = 40 / 25.4 * 96;

    public static BoardLabelLayout Fit(double pageWidth, double pageHeight, double x, double y, double width, double height)
    {
        double left = Math.Max(0, x), top = Math.Max(0, y);
        var availableWidth = Math.Min(x + width, pageWidth) - left;
        var availableHeight = Math.Min(y + height, pageHeight) - top;
        if (!double.IsFinite(pageWidth) || !double.IsFinite(pageHeight) ||
            !double.IsFinite(x + width) || !double.IsFinite(y + height) ||
            !(availableWidth > 0 && availableHeight > 0))
            throw new ArgumentException("打印机未提供有效的可打印区域，请检查纸张尺寸和方向。");

        var scale = Math.Min(1, Math.Min(availableWidth / LabelWidth, availableHeight / LabelHeight));
        var w = LabelWidth * scale;
        var h = LabelHeight * scale;
        return new(left + (availableWidth - w) / 2, top + (availableHeight - h) / 2, w, h);
    }
}
