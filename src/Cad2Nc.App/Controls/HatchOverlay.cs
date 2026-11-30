using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Cad2Nc.App.Controls;

/// <summary>
/// Lightweight 45-degree diagonal industrial hatching overlay clipped to its bounds.
/// </summary>
public sealed class HatchOverlay : Canvas
{
    private const double Step = 9.2;
    private const double StrokeWidth = 1.5;
    private const int MaxLines = 2000;

    [ThreadStatic]
    private static SolidColorBrush? s_lightStroke;
    [ThreadStatic]
    private static SolidColorBrush? s_darkStroke;

    private readonly ShapePath _path = new()
    {
        StrokeThickness = StrokeWidth,
        Stretch = Stretch.None,
        IsHitTestVisible = false
    };
    private RectangleGeometry? _clipRect;

    private double _lastWidth = double.NaN;
    private double _lastHeight = double.NaN;

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke),
        typeof(Brush),
        typeof(HatchOverlay),
        new PropertyMetadata(null, (sender, _) => ((HatchOverlay)sender).ApplyStroke()));

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public HatchOverlay()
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
            ? (s_darkStroke ??= new SolidColorBrush(Color.FromArgb(0x38, 0xED, 0xED, 0xED)))
            : (s_lightStroke ??= new SolidColorBrush(Color.FromArgb(0x38, 0x16, 0x16, 0x16)));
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

        if (Math.Abs(width - _lastWidth) < 0.25 && Math.Abs(height - _lastHeight) < 0.25)
            return;

        _lastWidth = width;
        _lastHeight = height;

        _clipRect ??= new RectangleGeometry();
        _clipRect.Rect = new Rect(0, 0, width, height);
        Clip = _clipRect;

        var geometry = new PathGeometry();
        var startX = Math.Floor(-height / Step) * Step;
        var endX = width + Step;
        var count = 0;

        for (var x = startX; x <= endX && count < MaxLines; x += Step, count++)
        {
            var figure = new PathFigure
            {
                StartPoint = new Point(x - 2, height + 2),
                IsClosed = false,
                IsFilled = false
            };
            figure.Segments.Add(new LineSegment { Point = new Point(x + height + 2, -2) });
            geometry.Figures.Add(figure);
        }

        _path.Data = geometry;
    }
}
