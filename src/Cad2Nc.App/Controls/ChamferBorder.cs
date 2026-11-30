using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Cad2Nc.App.Controls;

/// <summary>
/// Orthogonal container with a crisp 45-degree bottom-right chamfer rendered via a 0.5px-inset XAML Path
/// and an optional hardware-accelerated CompositionGeometricClip on the content host so animated fills/wipes
/// clip cleanly along the diagonal.
/// </summary>
public sealed class ChamferBorder : ContentControl
{
    private const double DiagonalInsetFactor = 0.5857864376269049; // 2 - sqrt(2)
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);
    private const int MaxDeviceRecoveryAttempts = 3;

    [ThreadStatic]
    private static SolidColorBrush? s_transparentBrush;

    private Grid? _root;
    private Grid? _clipHost;
    private ShapePath? _fillPath;
    private ShapePath? _strokePath;
    private RectangleGeometry? _rectClip;
    private CompositionPathGeometry? _clipGeometry;
    private CompositionGeometricClip? _geometricClip;
    private CanvasDevice? _subscribedDevice;
    private bool _deviceRecoveryPending;
    private int _recoveryAttempts;

    private double _lastWidth = double.NaN;
    private double _lastHeight = double.NaN;
    private double _lastCut = double.NaN;
    private double _lastStrokeThickness = double.NaN;
    private bool? _lastClipContent;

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

    public static readonly DependencyProperty ClipContentProperty = DependencyProperty.Register(
        nameof(ClipContent),
        typeof(bool),
        typeof(ChamferBorder),
        new PropertyMetadata(true, OnGeometryPropertyChanged));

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

    public bool ClipContent
    {
        get => (bool)GetValue(ClipContentProperty);
        set => SetValue(ClipContentProperty, value);
    }

    public ChamferBorder()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        if (_root is not null)
            _root.SizeChanged -= OnRootSizeChanged;

        DetachDeviceLost();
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
        if (_root is not null)
        {
            _root.SizeChanged -= OnRootSizeChanged;
            _root.SizeChanged += OnRootSizeChanged;
        }

        _deviceRecoveryPending = false;
        _recoveryAttempts = 0;
        ResetGeometryCache();
        SyncBrushesAndThickness();
        UpdateGeometry();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_root is not null)
            _root.SizeChanged -= OnRootSizeChanged;

        _deviceRecoveryPending = false;
        _recoveryAttempts = 0;
        DetachDeviceLost();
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
            s_transparentBrush ??= new SolidColorBrush(Colors.Transparent);
            _fillPath.Fill = Fill ?? s_transparentBrush;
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
        _lastClipContent = null;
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
        var clipContent = ClipContent;

        if (Math.Abs(w - _lastWidth) < 1e-4 &&
            Math.Abs(h - _lastHeight) < 1e-4 &&
            Math.Abs(cut - _lastCut) < 1e-4 &&
            Math.Abs(strokeThickness - _lastStrokeThickness) < 1e-4 &&
            _lastClipContent == clipContent)
        {
            return;
        }

        _lastWidth = w;
        _lastHeight = h;
        _lastCut = cut;
        _lastStrokeThickness = strokeThickness;
        _lastClipContent = clipContent;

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

        ApplyClip(w, h, cut, clipContent);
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

    private void ApplyClip(double w, double h, double cut, bool clipContent)
    {
        if (_clipHost is null)
            return;

        if (!clipContent)
        {
            DetachDeviceLost();
            ClearClip();
            return;
        }

        if (cut <= 0.01)
        {
            DetachDeviceLost();
            ReleaseCompositionClip();
            ApplyRectClip(w, h);
            return;
        }

        CanvasDevice? device = null;
        try
        {
            device = CanvasDevice.GetSharedDevice();
            SubscribeDeviceLost(device);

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

            using var canvasGeometry = CanvasGeometry.CreatePolygon(device, points);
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
            _deviceRecoveryPending = false;
            _recoveryAttempts = 0;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException)
        {
            var isDeviceLost = ex is COMException comEx &&
                ((device is not null && device.IsDeviceLost(comEx.HResult)) ||
                 comEx.HResult is DxgiErrorDeviceRemoved or DxgiErrorDeviceReset);
            ReleaseCompositionClip();
            ApplyRectClip(w, h);

            if (isDeviceLost && _recoveryAttempts < MaxDeviceRecoveryAttempts)
            {
                _recoveryAttempts++;
                ScheduleDeviceRecovery();
            }
        }
    }

    private void ApplyRectClip(double w, double h)
    {
        if (_clipHost is null)
            return;

        _rectClip ??= new RectangleGeometry();
        _rectClip.Rect = new Rect(0, 0, w, h);
        _clipHost.Clip = _rectClip;
    }

    private void SubscribeDeviceLost(CanvasDevice device)
    {
        if (ReferenceEquals(_subscribedDevice, device))
            return;

        DetachDeviceLost();
        _subscribedDevice = device;
        _subscribedDevice.DeviceLost += OnDeviceLost;
    }

    private void DetachDeviceLost()
    {
        if (_subscribedDevice is null)
            return;

        _subscribedDevice.DeviceLost -= OnDeviceLost;
        _subscribedDevice = null;
    }

    private void OnDeviceLost(CanvasDevice sender, object args)
    {
        sender.DeviceLost -= OnDeviceLost;
        if (ReferenceEquals(_subscribedDevice, sender))
            _subscribedDevice = null;

        _recoveryAttempts = 0;
        ScheduleDeviceRecovery();
    }

    private void ScheduleDeviceRecovery()
    {
        if (_deviceRecoveryPending)
            return;

        _deviceRecoveryPending = true;
        var dispatcher = DispatcherQueue;
        if (dispatcher is null)
        {
            _deviceRecoveryPending = false;
            return;
        }

        if (!dispatcher.TryEnqueue(RecoverAfterDeviceLost))
            _deviceRecoveryPending = false;
    }

    private void RecoverAfterDeviceLost()
    {
        _deviceRecoveryPending = false;
        DetachDeviceLost();
        ReleaseCompositionClip();
        ResetGeometryCache();

        if (IsLoaded)
            UpdateGeometry();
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
