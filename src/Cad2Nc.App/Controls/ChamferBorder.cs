using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Cad2Nc.App.Controls;

/// <summary>
/// Orthogonal container with a crisp 45-degree bottom-right chamfer rendered via a 0.5px-inset XAML Path
/// and a hardware-accelerated CompositionGeometricClip on the content host so animated fills/wipes
/// clip cleanly along the diagonal.
/// </summary>
public sealed class ChamferBorder : ContentControl
{
    private const double DiagonalInsetFactor = 0.5857864376269049; // 2 - sqrt(2)

    private static ControlTemplate? s_defaultTemplate;

    private Grid? _root;
    private Grid? _clipHost;
    private ShapePath? _fillPath;
    private ShapePath? _strokePath;
    private CompositionPathGeometry? _clipGeometry;
    private CompositionGeometricClip? _geometricClip;
    private SolidColorBrush? _transparentBrush;

    private double _lastWidth = double.NaN;
    private double _lastHeight = double.NaN;
    private double _lastCut = double.NaN;
    private double _lastStrokeThickness = double.NaN;

    public static readonly DependencyProperty CutSizeProperty = DependencyProperty.Register(
        nameof(CutSize),
        typeof(double),
        typeof(ChamferBorder),
        new PropertyMetadata(8.0, OnGeometryPropertyChanged));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill),
        typeof(Brush),
        typeof(ChamferBorder),
        new PropertyMetadata(null, OnVisualBrushChanged));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke),
        typeof(Brush),
        typeof(ChamferBorder),
        new PropertyMetadata(null, OnVisualBrushChanged));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(double),
        typeof(ChamferBorder),
        new PropertyMetadata(1.0, OnStrokeThicknessChanged));

    public double CutSize
    {
        get => (double)GetValue(CutSizeProperty);
        set => SetValue(CutSizeProperty, value);
    }

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public ChamferBorder()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Template = GetDefaultTemplate();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private static ControlTemplate GetDefaultTemplate()
    {
        return s_defaultTemplate ??= (ControlTemplate)XamlReader.Load(
            """
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             TargetType="ContentControl">
                <Grid x:Name="PART_Root">
                    <Canvas>
                        <Path x:Name="PART_FillPath" Stretch="None" />
                    </Canvas>
                    <Grid x:Name="PART_ClipHost">
                        <ContentPresenter x:Name="PART_ContentPresenter"
                                          Content="{TemplateBinding Content}"
                                          ContentTemplate="{TemplateBinding ContentTemplate}"
                                          ContentTransitions="{TemplateBinding ContentTransitions}"
                                          Margin="{TemplateBinding Padding}"
                                          HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"
                                          VerticalAlignment="{TemplateBinding VerticalContentAlignment}" />
                    </Grid>
                    <Canvas IsHitTestVisible="False">
                        <Path x:Name="PART_StrokePath"
                              IsHitTestVisible="False"
                              Stretch="None"
                              StrokeLineJoin="Miter"
                              StrokeMiterLimit="4" />
                    </Canvas>
                </Grid>
            </ControlTemplate>
            """);
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        if (_root is not null)
            _root.SizeChanged -= OnRootSizeChanged;

        ReleaseCompositionClip();

        _root = GetTemplateChild("PART_Root") as Grid;
        _clipHost = GetTemplateChild("PART_ClipHost") as Grid;
        _fillPath = GetTemplateChild("PART_FillPath") as ShapePath;
        _strokePath = GetTemplateChild("PART_StrokePath") as ShapePath;

        if (_root is not null)
            _root.SizeChanged += OnRootSizeChanged;

        ResetGeometryCache();
        SyncBrushesAndThickness();
        UpdateGeometry();
    }

    private static void OnGeometryPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ChamferBorder)d).UpdateGeometry();
    }

    private static void OnVisualBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ChamferBorder)d).SyncBrushesAndThickness();
    }

    private static void OnStrokeThicknessChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (ChamferBorder)d;
        control.SyncBrushesAndThickness();
        control.UpdateGeometry();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ResetGeometryCache();
        SyncBrushesAndThickness();
        UpdateGeometry();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ReleaseCompositionClip();
        ResetGeometryCache();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateGeometry();
    }

    private void SyncBrushesAndThickness()
    {
        if (_fillPath is not null)
        {
            _transparentBrush ??= new SolidColorBrush(Colors.Transparent);
            _fillPath.Fill = Fill ?? _transparentBrush;
        }

        if (_strokePath is not null)
        {
            var thickness = double.IsFinite(StrokeThickness) ? Math.Max(0, StrokeThickness) : 0;
            _strokePath.Stroke = Stroke;
            _strokePath.StrokeThickness = thickness;
        }
    }

    private void ResetGeometryCache()
    {
        _lastWidth = double.NaN;
        _lastHeight = double.NaN;
        _lastCut = double.NaN;
        _lastStrokeThickness = double.NaN;
    }

    private void UpdateGeometry()
    {
        if (_root is null || _fillPath is null || _strokePath is null)
            return;

        var w = _root.ActualWidth;
        var h = _root.ActualHeight;
        if (!double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0)
        {
            _fillPath.Data = null;
            _strokePath.Data = null;
            ClearClip();
            ResetGeometryCache();
            return;
        }

        var rawCut = double.IsFinite(CutSize) ? Math.Max(0, CutSize) : 0;
        var cut = Math.Min(rawCut, Math.Min(w, h) * 0.45);
        var strokeThickness = double.IsFinite(StrokeThickness) ? Math.Max(0, StrokeThickness) : 0;

        if (Math.Abs(w - _lastWidth) < 1e-4 &&
            Math.Abs(h - _lastHeight) < 1e-4 &&
            Math.Abs(cut - _lastCut) < 1e-4 &&
            Math.Abs(strokeThickness - _lastStrokeThickness) < 1e-4)
        {
            return;
        }

        _lastWidth = w;
        _lastHeight = h;
        _lastCut = cut;
        _lastStrokeThickness = strokeThickness;

        _fillPath.Data = CreatePolygonGeometry(0, 0, w, h, cut);

        if (strokeThickness > 0)
        {
            var inset = Math.Min(strokeThickness * 0.5, Math.Min(w, h) * 0.25);
            var innerW = w - inset * 2;
            var innerH = h - inset * 2;
            if (innerW > 0 && innerH > 0)
            {
                var insetCut = cut > 0.01
                    ? Math.Clamp(cut - inset * DiagonalInsetFactor, 0, Math.Min(innerW, innerH) * 0.48)
                    : 0;
                _strokePath.Data = CreatePolygonGeometry(inset, inset, w - inset, h - inset, insetCut);
            }
            else
            {
                _strokePath.Data = null;
            }
        }
        else
        {
            _strokePath.Data = null;
        }

        ApplyClip(w, h, cut);
    }

    private static PathGeometry CreatePolygonGeometry(double left, double top, double right, double bottom, double cut)
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(left, top),
            IsClosed = true,
            IsFilled = true
        };

        var segment = new PolyLineSegment();
        segment.Points.Add(new Point(right, top));
        if (cut > 0.01)
        {
            segment.Points.Add(new Point(right, bottom - cut));
            segment.Points.Add(new Point(right - cut, bottom));
        }
        else
        {
            segment.Points.Add(new Point(right, bottom));
        }
        segment.Points.Add(new Point(left, bottom));

        figure.Segments.Add(segment);

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private void ApplyClip(double w, double h, double cut)
    {
        if (_clipHost is null)
            return;

        if (cut <= 0.01)
        {
            ReleaseCompositionClip();
            _clipHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
            return;
        }

        try
        {
            var fw = (float)w;
            var fh = (float)h;
            var fcut = (float)cut;
            Vector2[] points =
            [
                new Vector2(0f, 0f),
                new Vector2(fw, 0f),
                new Vector2(fw, fh - fcut),
                new Vector2(fw - fcut, fh),
                new Vector2(0f, fh)
            ];

            using var canvasGeometry = CanvasGeometry.CreatePolygon(CanvasDevice.GetSharedDevice(), points);
            var compositionPath = new CompositionPath(canvasGeometry);
            var visual = ElementCompositionPreview.GetElementVisual(_clipHost);
            var compositor = visual.Compositor;

            if (_clipGeometry is null || _geometricClip is null)
            {
                _clipGeometry = compositor.CreatePathGeometry(compositionPath);
                _geometricClip = compositor.CreateGeometricClip(_clipGeometry);
            }
            else
            {
                _clipGeometry.Path = compositionPath;
            }

            _clipHost.Clip = null;
            visual.Clip = _geometricClip;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException)
        {
            ReleaseCompositionClip();
            _clipHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        }
    }

    private void ClearClip()
    {
        ReleaseCompositionClip();
        if (_clipHost is not null)
            _clipHost.Clip = null;
    }

    private void ReleaseCompositionClip()
    {
        if (_clipHost is not null)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(_clipHost);
                if (ReferenceEquals(visual.Clip, _geometricClip))
                    visual.Clip = null;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                // Visual already detached or device unavailable.
            }
        }

        _geometricClip?.Dispose();
        _geometricClip = null;
        _clipGeometry?.Dispose();
        _clipGeometry = null;
    }
}
