using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Cad2Nc.Application;
using Cad2Nc.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Cad2Nc.App.Controls;

/// <summary>A virtualized-list friendly vector thumbnail with no per-row GPU surface.</summary>
public sealed class ContourThumbnail : UserControl
{
    private sealed record CachedPoints(ImmutableArray<Point2> Points);
    private sealed record Palette(SolidColorBrush FrameBackground, SolidColorBrush FrameBorder, SolidColorBrush ShapeStroke);

    private static readonly ConditionalWeakTable<Contour, CachedPoints> Cache = new();

    [ThreadStatic]
    private static Palette? s_lightPalette;
    [ThreadStatic]
    private static Palette? s_darkPalette;

    private static Palette GetPalette(bool dark)
    {
        ref var slot = ref (dark ? ref s_darkPalette : ref s_lightPalette);
        return slot ??= new Palette(
            new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0x19, 0x19, 0x19)
                : Color.FromArgb(0xFF, 0xF4, 0xF4, 0xF2)),
            new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0x35, 0x35, 0x35)
                : Color.FromArgb(0xFF, 0xD9, 0xD9, 0xD6)),
            new SolidColorBrush(dark
                ? Color.FromArgb(0xFF, 0xED, 0xED, 0xED)
                : Color.FromArgb(0xFF, 0x16, 0x16, 0x16)));
    }

    private readonly Border _frame = new()
    {
        CornerRadius = new CornerRadius(0),
        BorderThickness = new Thickness(1),
        IsHitTestVisible = false
    };
    private readonly ShapePath _shape = new()
    {
        StrokeThickness = 1.5,
        StrokeLineJoin = PenLineJoin.Miter,
        StrokeMiterLimit = 4,
        Stretch = Stretch.None,
        IsHitTestVisible = false
    };
    private bool? _appliedDark;

    public static readonly DependencyProperty ContourProperty = DependencyProperty.Register(
        nameof(Contour), typeof(Contour), typeof(ContourThumbnail),
        new PropertyMetadata(null, (sender, _) => ((ContourThumbnail)sender).UpdateContour()));

    public Contour? Contour
    {
        get => (Contour?)GetValue(ContourProperty);
        set => SetValue(ContourProperty, value);
    }

    public ContourThumbnail()
    {
        Width = Height = ContourThumbnailGeometry.Size;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
        IsHitTestVisible = false;

        var shapeHost = new Grid
        {
            Width = ContourThumbnailGeometry.Size,
            Height = ContourThumbnailGeometry.Size,
            IsHitTestVisible = false
        };
        shapeHost.Children.Add(_shape);

        var viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            Child = shapeHost
        };

        var root = new Grid
        {
            IsHitTestVisible = false
        };
        root.Children.Add(_frame);
        root.Children.Add(viewbox);
        Content = root;

        ActualThemeChanged += (_, _) => ApplyPalette();
        ApplyPalette();
    }

    private void ApplyPalette()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        if (_appliedDark == dark)
            return;

        _appliedDark = dark;
        var palette = GetPalette(dark);
        _frame.Background = palette.FrameBackground;
        _frame.BorderBrush = palette.FrameBorder;
        _shape.Stroke = palette.ShapeStroke;
    }

    private void UpdateContour()
    {
        if (Contour is not { } contour) { _shape.Data = null; return; }
        var points = Cache.GetValue(contour, static key => new CachedPoints(ContourThumbnailGeometry.Create(key))).Points;
        AutomationProperties.SetName(this, $"轮廓 {contour.Id} 的形状");
        if (points.Length < 2) { _shape.Data = null; return; }
        var figure = new PathFigure { StartPoint = new Point(points[0].X, points[0].Y), IsClosed = true, IsFilled = false };
        var segment = new PolyLineSegment();
        for (var index = 1; index < points.Length - 1; index++)
            segment.Points.Add(new Point(points[index].X, points[index].Y));
        figure.Segments.Add(segment);
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        _shape.Data = geometry;
    }
}
