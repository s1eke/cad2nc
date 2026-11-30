using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Cad2Nc.App.Controls;

/// <summary>
/// Subtle open topographic / machining Bezier contour ground anchored in top-right and bottom-left corners only.
/// </summary>
public sealed class ContourGround : Canvas
{
    [ThreadStatic]
    private static SolidColorBrush? s_lightStroke;
    [ThreadStatic]
    private static SolidColorBrush? s_darkStroke;

    private readonly ShapePath _path = new()
    {
        StrokeThickness = 1.0,
        Stretch = Stretch.None,
        IsHitTestVisible = false
    };
    private RectangleGeometry? _clipRect;

    private double _lastWidth = double.NaN;
    private double _lastHeight = double.NaN;

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke),
        typeof(Brush),
        typeof(ContourGround),
        new PropertyMetadata(null, (sender, _) => ((ContourGround)sender).ApplyStroke()));

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public ContourGround()
    {
        IsHitTestVisible = false;
        Children.Add(_path);
        SizeChanged += OnSizeChanged;
        ActualThemeChanged += (_, _) => ApplyStroke();
        Loaded += (_, _) =>
        {
            ApplyStroke();
            RebuildGeometry(ActualWidth, ActualHeight);
        };
        ApplyStroke();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RebuildGeometry(e.NewSize.Width, e.NewSize.Height);
    }

    private void ApplyStroke()
    {
        if (Stroke is { } custom)
        {
            _path.Stroke = custom;
            return;
        }

        var dark = ActualTheme == ElementTheme.Dark;
        _path.Stroke = dark
            ? (s_darkStroke ??= new SolidColorBrush(Color.FromArgb(0x17, 0xED, 0xED, 0xED)))
            : (s_lightStroke ??= new SolidColorBrush(Color.FromArgb(0x17, 0x16, 0x16, 0x16)));
    }

    private void RebuildGeometry(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
        {
            _path.Data = null;
            Clip = null;
            _lastWidth = double.NaN;
            _lastHeight = double.NaN;
            return;
        }

        if (Math.Abs(width - _lastWidth) < 0.5 && Math.Abs(height - _lastHeight) < 0.5)
            return;

        _lastWidth = width;
        _lastHeight = height;

        _clipRect ??= new RectangleGeometry();
        _clipRect.Rect = new Rect(0, 0, width, height);
        Clip = _clipRect;

        var rx = Math.Min(width * 0.85, Math.Clamp(width * 0.46, 180, 560));
        var ry = Math.Min(height * 0.85, Math.Clamp(height * 0.48, 160, 440));

        var geometry = new PathGeometry();

        // Top-right corner open topographic contours (u grows left from right edge, v grows down from top edge).
        Point Tr(double u, double v) => new(width - u * rx, v * ry);

        AddOpenContour(geometry,
            Tr(0.24, -0.04),
            Tr(0.21, 0.08), Tr(0.16, 0.14), Tr(0.11, 0.18),
            Tr(0.06, 0.22), Tr(0.02, 0.23), Tr(-0.04, 0.24));

        AddOpenContour(geometry,
            Tr(0.42, -0.04),
            Tr(0.39, 0.12), Tr(0.30, 0.22), Tr(0.22, 0.29),
            Tr(0.14, 0.35), Tr(0.05, 0.38), Tr(-0.04, 0.41));

        AddOpenContour(geometry,
            Tr(0.61, -0.04),
            Tr(0.56, 0.18), Tr(0.47, 0.30), Tr(0.35, 0.40),
            Tr(0.23, 0.49), Tr(0.10, 0.54), Tr(-0.04, 0.59));

        AddOpenContour(geometry,
            Tr(0.79, -0.04),
            Tr(0.74, 0.22), Tr(0.61, 0.40), Tr(0.47, 0.52),
            Tr(0.33, 0.64), Tr(0.16, 0.71), Tr(-0.04, 0.77));

        AddOpenContour(geometry,
            Tr(0.98, -0.04),
            Tr(0.91, 0.26), Tr(0.77, 0.49), Tr(0.60, 0.65),
            Tr(0.43, 0.80), Tr(0.22, 0.88), Tr(-0.04, 0.96));

        // Bottom-left corner open topographic contours (u grows right from left edge, v grows up from bottom edge).
        Point Bl(double u, double v) => new(u * rx, height - v * ry);

        AddOpenContour(geometry,
            Bl(-0.04, 0.26),
            Bl(0.06, 0.24), Bl(0.14, 0.18), Bl(0.19, 0.12),
            Bl(0.23, 0.07), Bl(0.25, 0.02), Bl(0.27, -0.04));

        AddOpenContour(geometry,
            Bl(-0.04, 0.44),
            Bl(0.11, 0.40), Bl(0.23, 0.32), Bl(0.31, 0.21),
            Bl(0.38, 0.12), Bl(0.42, 0.04), Bl(0.45, -0.04));

        AddOpenContour(geometry,
            Bl(-0.04, 0.62),
            Bl(0.16, 0.57), Bl(0.33, 0.45), Bl(0.45, 0.31),
            Bl(0.55, 0.19), Bl(0.60, 0.07), Bl(0.64, -0.04));

        AddOpenContour(geometry,
            Bl(-0.04, 0.80),
            Bl(0.20, 0.74), Bl(0.42, 0.59), Bl(0.57, 0.42),
            Bl(0.71, 0.26), Bl(0.78, 0.11), Bl(0.83, -0.04));

        AddOpenContour(geometry,
            Bl(-0.04, 0.97),
            Bl(0.25, 0.91), Bl(0.52, 0.73), Bl(0.70, 0.52),
            Bl(0.86, 0.34), Bl(0.95, 0.16), Bl(1.01, -0.04));

        _path.Data = geometry;
    }

    private static void AddOpenContour(
        PathGeometry geometry,
        Point start,
        Point c1, Point c2, Point mid,
        Point c3, Point c4, Point end)
    {
        var figure = new PathFigure
        {
            StartPoint = start,
            IsClosed = false,
            IsFilled = false
        };
        figure.Segments.Add(new BezierSegment { Point1 = c1, Point2 = c2, Point3 = mid });
        figure.Segments.Add(new BezierSegment { Point1 = c3, Point2 = c4, Point3 = end });
        geometry.Figures.Add(figure);
    }
}
