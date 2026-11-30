using Cad2Nc.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Cad2Nc.App.Controls;

/// <summary>Symbolic retained-material and tool-center relationship, not a contour preview.</summary>
public sealed class MachiningSideDiagram : UserControl
{
    private const double PlateLeft = 8;
    private const double PlateTop = 7;
    private const double PlateRight = 120;
    private const double PlateBottom = 71;
    private const double CenterX = 64;
    private const double CenterY = 39;
    private const double ContourRadius = 25;
    private const double HatchStep = 7.0;

    private sealed class Palette
    {
        public required SolidColorBrush FrameBackground { get; init; }
        public required SolidColorBrush FrameBorder { get; init; }
        public required SolidColorBrush Material { get; init; }
        public required SolidColorBrush Hatch { get; init; }
        public required SolidColorBrush PlateRule { get; init; }
        public required SolidColorBrush Edge { get; init; }
        public required SolidColorBrush Tool { get; init; }
        public required SolidColorBrush SignalFill { get; init; }
        public required SolidColorBrush SignalSolid { get; init; }
        public required SolidColorBrush InkDark { get; init; }
        public required SolidColorBrush CutterStroke { get; init; }
    }

    [ThreadStatic]
    private static Palette? s_lightPalette;
    [ThreadStatic]
    private static Palette? s_darkPalette;

    private static Palette GetPalette(bool dark)
    {
        ref var slot = ref (dark ? ref s_darkPalette : ref s_lightPalette);
        if (slot is not null)
            return slot;

        var signalSolid = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFA, 0x00));
        var inkDark = new SolidColorBrush(Color.FromArgb(0xFF, 0x16, 0x16, 0x16));
        slot = new Palette
        {
            FrameBackground = new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0x19, 0x19, 0x19)
                : Color.FromArgb(0xFF, 0xF4, 0xF4, 0xF2)),
            FrameBorder = new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0x35, 0x35, 0x35)
                : Color.FromArgb(0xFF, 0xD9, 0xD9, 0xD6)),
            Material = new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0x2E, 0x2E, 0x2E)
                : Color.FromArgb(0xFF, 0xE4, 0xE4, 0xE0)),
            Hatch = new SolidColorBrush(dark
                ? Color.FromArgb(0x2E, 0xED, 0xED, 0xED)
                : Color.FromArgb(0x2E, 0x16, 0x16, 0x16)),
            PlateRule = new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0x52, 0x52, 0x52)
                : Color.FromArgb(0xFF, 0x8A, 0x8A, 0x86)),
            Edge = new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0x34, 0xD3, 0x99)
                : Color.FromArgb(0xFF, 0x0F, 0x8A, 0x5F)),
            Tool = new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8)
                : Color.FromArgb(0xFF, 0x02, 0x84, 0xC7)),
            SignalFill = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFA, 0x00)),
            SignalSolid = signalSolid,
            InkDark = inkDark,
            CutterStroke = dark ? signalSolid : inkDark
        };
        return slot;
    }

    private readonly Border _frame = new()
    {
        CornerRadius = new CornerRadius(0),
        BorderThickness = new Thickness(1),
        HorizontalAlignment = HorizontalAlignment.Left
    };
    private readonly Canvas _drawing = new() { Width = 128, Height = 78 };
    private readonly TextBlock _description = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _footnote = new() { Text = "加工侧示意 │ 非实际轮廓", FontSize = 10, Opacity = 0.65, TextWrapping = TextWrapping.Wrap };

    public static readonly DependencyProperty SideProperty = DependencyProperty.Register(
        nameof(Side), typeof(CutSide), typeof(MachiningSideDiagram),
        new PropertyMetadata(CutSide.Outside, (sender, _) => ((MachiningSideDiagram)sender).DrawDiagram()));

    public CutSide Side
    {
        get => (CutSide)GetValue(SideProperty);
        set => SetValue(SideProperty, value);
    }

    public MachiningSideDiagram()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        _frame.Child = _drawing;
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(_frame);
        stack.Children.Add(_description);
        stack.Children.Add(_footnote);
        Content = stack;
        ActualThemeChanged += (_, _) => DrawDiagram();
        DrawDiagram();
    }

    private void DrawDiagram()
    {
        _drawing.Children.Clear();
        var dark = ActualTheme == ElementTheme.Dark;
        var palette = GetPalette(dark);

        _frame.Background = palette.FrameBackground;
        _frame.BorderBrush = palette.FrameBorder;

        var material = palette.Material;
        var hatch = palette.Hatch;
        var plateRule = palette.PlateRule;
        var edge = palette.Edge;
        var tool = palette.Tool;
        var signalFill = palette.SignalFill;
        var signalSolid = palette.SignalSolid;
        var inkDark = palette.InkDark;
        var cutterStroke = palette.CutterStroke;

        var isInside = Side == CutSide.Inside;
        if (isInside)
        {
            var region = new GeometryGroup { FillRule = FillRule.EvenOdd };
            region.Children.Add(new RectangleGeometry { Rect = new Rect(PlateLeft, PlateTop, PlateRight - PlateLeft, PlateBottom - PlateTop) });
            region.Children.Add(new EllipseGeometry { Center = new Point(CenterX, CenterY), RadiusX = ContourRadius, RadiusY = ContourRadius });
            _drawing.Children.Add(new ShapePath { Data = region, Fill = material });
            _drawing.Children.Add(new ShapePath
            {
                Data = BuildRetainedHatchGeometry(isInside: true),
                Stroke = hatch,
                StrokeThickness = 1.2,
                Stretch = Stretch.None
            });
            var plateOutline = new Rectangle
            {
                Width = PlateRight - PlateLeft,
                Height = PlateBottom - PlateTop,
                Stroke = plateRule,
                StrokeThickness = 1.0
            };
            Canvas.SetLeft(plateOutline, PlateLeft);
            Canvas.SetTop(plateOutline, PlateTop);
            _drawing.Children.Add(plateOutline);
        }
        else
        {
            var retained = new Ellipse { Width = ContourRadius * 2, Height = ContourRadius * 2, Fill = material };
            Canvas.SetLeft(retained, CenterX - ContourRadius);
            Canvas.SetTop(retained, CenterY - ContourRadius);
            _drawing.Children.Add(retained);
            _drawing.Children.Add(new ShapePath
            {
                Data = BuildRetainedHatchGeometry(isInside: false),
                Stroke = hatch,
                StrokeThickness = 1.2,
                Stretch = Stretch.None
            });
        }

        var contour = new Ellipse { Width = ContourRadius * 2, Height = ContourRadius * 2, Stroke = edge, StrokeThickness = 1.6 };
        Canvas.SetLeft(contour, CenterX - ContourRadius);
        Canvas.SetTop(contour, CenterY - ContourRadius);
        _drawing.Children.Add(contour);

        var routeRadius = isInside ? 17d : 33d;
        var route = new Ellipse
        {
            Width = routeRadius * 2,
            Height = routeRadius * 2,
            Stroke = tool,
            StrokeThickness = 1.3,
            StrokeDashArray = new DoubleCollection { 3, 3 }
        };
        Canvas.SetLeft(route, CenterX - routeRadius);
        Canvas.SetTop(route, CenterY - routeRadius);
        _drawing.Children.Add(route);

        var cutter = new Ellipse
        {
            Width = 16,
            Height = 16,
            Stroke = cutterStroke,
            StrokeThickness = 1.6,
            Fill = signalFill
        };
        Canvas.SetLeft(cutter, CenterX + routeRadius - 8);
        Canvas.SetTop(cutter, CenterY - 8);
        _drawing.Children.Add(cutter);

        var center = new Rectangle
        {
            Width = 4,
            Height = 4,
            Fill = signalSolid,
            Stroke = dark ? null : inkDark,
            StrokeThickness = dark ? 0 : 0.8
        };
        Canvas.SetLeft(center, CenterX + routeRadius - 2);
        Canvas.SetTop(center, CenterY - 2);
        _drawing.Children.Add(center);

        _description.Text = isInside ? "保留孔外材料 │ 蓝线为孔内刀心" : "保留轮廓内材料 │ 蓝线为外侧刀心";
        AutomationProperties.SetName(this, _description.Text + "。通用示意，非实际轮廓。");
    }

    private static PathGeometry BuildRetainedHatchGeometry(bool isInside)
    {
        var geometry = new PathGeometry();
        const double radiusSq = ContourRadius * ContourRadius;
        const double minC = PlateLeft + PlateTop;
        const double maxC = PlateRight + PlateBottom;

        for (var c = minC + HatchStep * 0.5; c < maxC; c += HatchStep)
        {
            var delta = CenterX + CenterY - c;
            var distSq = delta * delta * 0.5;
            var hitsCircle = distSq < radiusSq - 1e-6;
            double circleT0 = 0, circleT1 = 0;
            if (hitsCircle)
            {
                var mid = (CenterX + c - CenterY) * 0.5;
                var half = Math.Sqrt((radiusSq - distSq) * 0.5);
                circleT0 = mid - half;
                circleT1 = mid + half;
            }

            if (!isInside)
            {
                if (hitsCircle)
                    AddSegment(geometry, c, circleT0, circleT1);
                continue;
            }

            var rectT0 = Math.Max(PlateLeft, c - PlateBottom);
            var rectT1 = Math.Min(PlateRight, c - PlateTop);
            if (rectT1 <= rectT0 + 0.25)
                continue;

            if (!hitsCircle || circleT1 <= rectT0 || circleT0 >= rectT1)
            {
                AddSegment(geometry, c, rectT0, rectT1);
            }
            else
            {
                if (circleT0 > rectT0 + 0.25)
                    AddSegment(geometry, c, rectT0, Math.Min(circleT0, rectT1));
                if (circleT1 < rectT1 - 0.25)
                    AddSegment(geometry, c, Math.Max(circleT1, rectT0), rectT1);
            }
        }

        return geometry;
    }

    private static void AddSegment(PathGeometry geometry, double c, double t0, double t1)
    {
        if (t1 <= t0 + 0.25)
            return;
        var figure = new PathFigure
        {
            StartPoint = new Point(t0, c - t0),
            IsClosed = false,
            IsFilled = false
        };
        figure.Segments.Add(new LineSegment { Point = new Point(t1, c - t1) });
        geometry.Figures.Add(figure);
    }
}
