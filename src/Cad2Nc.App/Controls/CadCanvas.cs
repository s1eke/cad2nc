using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Cad2Nc.Application;
using Cad2Nc.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;

namespace Cad2Nc.App.Controls;

public readonly record struct ScenePoint(double X, double Y);
public enum ScenePathKind { Source, Stock, Finished, Rapid, Toolpath }
public sealed record ScenePath(string Id, IReadOnlyList<ScenePoint> Points, ScenePathKind Kind,
    bool IsMachined = true, int Order = 0, bool HitTestInterior = false);
public sealed record ContourPickedEventArgs(string Id, bool ExtendSelection);
public sealed record CanvasViewport(double CenterX, double CenterY, double Scale);

/// <summary>GPU rendered 2D inspection view. CAD coordinates remain doubles until viewport conversion.</summary>
public sealed class CadCanvas : UserControl
{
    private readonly record struct CachedPath(ScenePath Path, double MinX, double MinY, double MaxX, double MaxY, bool HasBounds);

    private readonly CanvasControl _canvas = new();
    private CachedPath[] _entries = [];
    private CachedPath[] _renderOrder = [];
    private readonly HashSet<string> _focused = [];
    private double _referenceX, _referenceY, _centerX, _centerY, _scale = 1;
    private bool _pendingFit = true, _autoFit = true, _dragging;
    private Windows.Foundation.Point _lastPointer;
    private bool _showSource = true, _showFinished = true, _showRapid = true;
    private bool _showToolpaths = true, _showDirections = true, _staticDirty = true, _released, _isPlanStale;
    private ScenePoint _origin;
    private string _originLabel = "CAD";
    private string _emptyTitle = "打开文件，开始工作";
    private string _emptySubtitle = "打开 DWG / DXF 生成刀路，或打开 NC 查看轨迹";
    private CanvasRenderTarget? _staticImage, _travelledImage;
    private double _cacheWidth, _cacheHeight;
    private float _cacheDpi;
    private NcPlaybackProgram? _playbackProgram;
    private NcPlaybackFrame? _playbackFrame;
    private ScenePoint _playbackOrigin;
    private double _toolDiameter;
    private int _completedMotionCount;
    private bool _travelledDirty = true;
    // Identical XY cuts recur at every depth. Draw each once in the accumulated image.
    private readonly HashSet<(double Ax, double Ay, double Bx, double By, NcMotionKind Kind)> _travelledSegments = [];

    // Endfield Carbon Optical Stage palette (Section 6.1)
    private static readonly Color CanvasBackground = Color.FromArgb(0xFF, 0x14, 0x15, 0x17);
    private static readonly Color GridMinorColor = Color.FromArgb(0xFF, 0x1D, 0x1F, 0x22);
    private static readonly Color GridMajorColor = Color.FromArgb(0xFF, 0x27, 0x2A, 0x2E);
    private static readonly Color OriginAxisColor = Color.FromArgb(0xFF, 0x3B, 0x3F, 0x46);
    private static readonly Color TickTextColor = Color.FromArgb(0xFF, 0x78, 0x7D, 0x87);
    private static readonly Color CrosshairColor = Color.FromArgb(0xFF, 0x9A, 0xA0, 0xAA);
    private static readonly Color OriginLabelColor = Color.FromArgb(0xFF, 0xC6, 0xCB, 0xD4);
    private static readonly Color CarbonInk = Color.FromArgb(0xFF, 0x16, 0x16, 0x16);
    private static readonly Color OrderTextColor = Color.FromArgb(0xFF, 0xED, 0xED, 0xED);

    // CAD & toolpath vector palette
    private static readonly Color SourceExcludedColor = Color.FromArgb(0xFF, 0x4D, 0x52, 0x5C);
    private static readonly Color SourceIncludedColor = Color.FromArgb(0xFF, 0x8F, 0x96, 0xA3);
    private static readonly Color StockColor = Color.FromArgb(0xFF, 0xD4, 0x9B, 0x38);
    private static readonly Color FinishedColor = Color.FromArgb(0xFF, 0x34, 0xD3, 0x99);
    private static readonly Color ToolpathColor = Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8);
    private static readonly Color RapidColor = Color.FromArgb(0xFF, 0x7D, 0x6B, 0x48);
    private static readonly Color SignalColor = Color.FromArgb(0xFF, 0xFF, 0xFA, 0x00);

    // UCS & playback telemetry palette
    private static readonly Color UcsAxisXColor = Color.FromArgb(0xFF, 0xE0, 0x5A, 0x52);
    private static readonly Color UcsAxisYColor = Color.FromArgb(0xFF, 0x34, 0xD3, 0x99);
    private static readonly Color PlayedLinear = Color.FromArgb(0xFF, 0x00, 0xFF, 0xA2);
    private static readonly Color PlayedRapid = Color.FromArgb(0xFF, 0xFF, 0xB3, 0x1F);
    private static readonly Color CutterCutFill = Color.FromArgb(0x2E, 0xFF, 0xFA, 0x00);
    private static readonly Color CutterRapidFill = Color.FromArgb(0x28, 0xFF, 0xB3, 0x1F);

    private readonly CanvasTextFormat _labelFormat = new()
    {
        FontFamily = "Consolas",
        FontSize = 10.5f,
        WordWrapping = CanvasWordWrapping.NoWrap
    };
    private readonly CanvasTextFormat _rightLabelFormat = new()
    {
        FontFamily = "Consolas",
        FontSize = 10.5f,
        HorizontalAlignment = CanvasHorizontalAlignment.Right,
        WordWrapping = CanvasWordWrapping.NoWrap
    };
    private readonly CanvasTextFormat _tagFormat = new()
    {
        FontFamily = "Consolas",
        FontSize = 10.5f,
        HorizontalAlignment = CanvasHorizontalAlignment.Center,
        VerticalAlignment = CanvasVerticalAlignment.Center,
        WordWrapping = CanvasWordWrapping.NoWrap
    };
    private readonly CanvasTextFormat _emptyTitleFormat = new()
    {
        FontFamily = "Microsoft YaHei UI",
        FontSize = 22,
        FontWeight = new FontWeight { Weight = 700 },
        HorizontalAlignment = CanvasHorizontalAlignment.Center
    };
    private readonly CanvasTextFormat _emptySubtitleFormat = new()
    {
        FontFamily = "Microsoft YaHei UI",
        FontSize = 12.5f,
        HorizontalAlignment = CanvasHorizontalAlignment.Center
    };
    private readonly CanvasStrokeStyle _sourceDashed = new() { CustomDashStyle = [4f, 4f], LineJoin = CanvasLineJoin.Miter };
    private readonly CanvasStrokeStyle _stockDashed = new() { CustomDashStyle = [6f, 3f], LineJoin = CanvasLineJoin.Miter };
    private readonly CanvasStrokeStyle _rapidDashed = new() { CustomDashStyle = [3f, 4f], LineJoin = CanvasLineJoin.Miter };
    private readonly CanvasStrokeStyle _playedRapidDashed = new() { CustomDashStyle = [3f, 3f], LineJoin = CanvasLineJoin.Miter };
    private readonly CanvasStrokeStyle _solidMiter = new() { LineJoin = CanvasLineJoin.Miter };

    public event EventHandler<ContourPickedEventArgs>? ContourPicked;
    public event EventHandler<ScenePoint>? CoordinateChanged;
    public event EventHandler<CanvasViewport>? ViewportChanged;
    public event EventHandler? AutoFitReset;
    public ScenePoint Origin { get => _origin; set { if (_origin == value) return; _origin = value; InvalidateScene(); } }
    public string OriginLabel { get => _originLabel; set { if (_originLabel == value) return; _originLabel = value; InvalidateScene(); } }
    public string EmptyTitle { get => _emptyTitle; set { if (_emptyTitle == value) return; _emptyTitle = value; InvalidateScene(); } }
    public string EmptySubtitle { get => _emptySubtitle; set { if (_emptySubtitle == value) return; _emptySubtitle = value; InvalidateScene(); } }
    public bool ShowToolpaths { get => _showToolpaths; set { if (_showToolpaths == value) return; _showToolpaths = value; InvalidateScene(true); } }
    public bool ShowDirections { get => _showDirections; set { if (_showDirections == value) return; _showDirections = value; InvalidateScene(); } }
    public bool ShowSource { get => _showSource; set { if (_showSource == value) return; _showSource = value; InvalidateScene(); } }
    public bool ShowFinished { get => _showFinished; set { if (_showFinished == value) return; _showFinished = value; InvalidateScene(); } }
    public bool ShowRapid { get => _showRapid; set { if (_showRapid == value) return; _showRapid = value; InvalidateScene(true); } }
    /// <summary>Presentation state is independent of geometry identity and the workbench phase.</summary>
    public bool IsPlanStale { get => _isPlanStale; set { if (_isPlanStale == value) return; _isPlanStale = value; InvalidateScene(); } }

    private const VirtualKey KeyOemPlus = (VirtualKey)0xBB;
    private const VirtualKey KeyOemMinus = (VirtualKey)0xBD;

    public CadCanvas()
    {
        IsTabStop = true;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "刀路预览。滚轮缩放，中键拖动，单击选择轮廓，F 适应窗口。");
        Content = _canvas;
        _canvas.ClearColor = CanvasBackground;
        // Win2D raises CreateResources again after device loss and DPI changes.
        _canvas.CreateResources += Canvas_CreateResources;
        _canvas.Draw += Draw;
        _canvas.SizeChanged += Canvas_SizeChanged;
        Unloaded += CadCanvas_Unloaded;
        _canvas.PointerWheelChanged += Wheel;
        _canvas.PointerPressed += Pressed;
        _canvas.PointerMoved += Moved;
        _canvas.PointerReleased += Released;
        _canvas.PointerCaptureLost += Canvas_PointerCaptureLost;
        KeyDown += Keyboard;
    }

    private void Canvas_CreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args) => ReleaseDrawingCaches();
    private void Canvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_pendingFit || _autoFit) FitEntries(_entries, keepAutoFit: true, notifyViewport: false);
        else InvalidateScene(true);
    }
    private void Canvas_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _dragging = false;
    private void CadCanvas_Unloaded(object sender, RoutedEventArgs e) => ReleaseDrawingCaches();

    public void SetScene(IReadOnlyList<ScenePath> paths, bool fit = false)
    {
        // Keeping a stable double precision reference preserves the viewport across selection edits.
        var worldCenterX = _centerX + _referenceX;
        var worldCenterY = _centerY + _referenceY;

        var count = paths.Count;
        var entries = count == 0 ? [] : new CachedPath[count];
        var sceneMinX = double.PositiveInfinity;
        var sceneMinY = double.PositiveInfinity;
        var hasAnyPoint = false;

        for (var i = 0; i < count; i++)
        {
            var path = paths[i];
            var points = path.Points;
            if (points.Count == 0)
            {
                entries[i] = new CachedPath(path, 0, 0, 0, 0, false);
                continue;
            }

            var minX = points[0].X;
            var maxX = minX;
            var minY = points[0].Y;
            var maxY = minY;
            for (var j = 1; j < points.Count; j++)
            {
                var pt = points[j];
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.Y > maxY) maxY = pt.Y;
            }

            entries[i] = new CachedPath(path, minX, minY, maxX, maxY, true);
            if (minX < sceneMinX) sceneMinX = minX;
            if (minY < sceneMinY) sceneMinY = minY;
            hasAnyPoint = true;
        }

        _entries = entries;
        RebuildRenderOrder();

        if (fit && hasAnyPoint)
        {
            _referenceX = sceneMinX;
            _referenceY = sceneMinY;
            _centerX = worldCenterX - _referenceX;
            _centerY = worldCenterY - _referenceY;
        }
        if (fit || _pendingFit) FitToContent(); else InvalidateScene();
    }

    public void SetFocused(IEnumerable<string> ids)
    {
        _focused.Clear();
        _focused.UnionWith(ids);
        RebuildRenderOrder();
        InvalidateScene();
    }

    private void RebuildRenderOrder()
    {
        if (_entries.Length == 0)
        {
            _renderOrder = [];
            return;
        }

        // Preserve stable render order: grouped by ScenePathKind, with unfocused paths before focused paths.
        _renderOrder = [.. _entries.OrderBy(e => e.Path.Kind).ThenBy(e => _focused.Contains(e.Path.Id))];
    }

    /// <summary>Install only the generated NC program; its coordinates are relative to the supplied G54 origin.</summary>
    public void SetPlayback(NcPlaybackProgram? program, ScenePoint origin, double toolDiameter)
    {
        if (ReferenceEquals(program, _playbackProgram) && origin == _playbackOrigin && toolDiameter == _toolDiameter) return;
        _playbackProgram = program;
        _playbackOrigin = origin;
        _toolDiameter = double.IsFinite(toolDiameter) ? Math.Max(0, toolDiameter) : 0;
        _playbackFrame = null;
        ResetTravelled();
        InvalidateCanvas();
    }

    /// <summary>Update the animated overlay without rebuilding the static CAD drawing.</summary>
    public void UpdatePlayback(NcPlaybackFrame? frame)
    {
        if (_playbackProgram is null || frame?.MotionIndex < 0 || frame?.MotionIndex >= _playbackProgram.Motions.Length) frame = null;
        if (frame is null || frame.MotionIndex < _completedMotionCount) ResetTravelled();
        _playbackFrame = frame;
        InvalidateCanvas();
    }

    private void InvalidateCanvas() { if (!_released) _canvas.Invalidate(); }

    private void InvalidateScene(bool resetTravelled = false)
    {
        _staticDirty = true;
        if (resetTravelled) ResetTravelled();
        InvalidateCanvas();
    }

    private void ResetTravelled()
    {
        _completedMotionCount = 0;
        _travelledDirty = true;
        _travelledSegments.Clear();
    }

    private void ReleaseDrawingCaches()
    {
        _staticImage?.Dispose(); _staticImage = null;
        _travelledImage?.Dispose(); _travelledImage = null;
        _staticDirty = true;
        ResetTravelled();
    }

    public CanvasViewport GetViewport() => new(_centerX + _referenceX, _centerY + _referenceY, _scale);
    public void RestoreViewport(CanvasViewport viewport)
    {
        if (!double.IsFinite(viewport.CenterX) || !double.IsFinite(viewport.CenterY) || !double.IsFinite(viewport.Scale) || viewport.Scale <= 0) return;
        _centerX = viewport.CenterX - _referenceX; _centerY = viewport.CenterY - _referenceY;
        _scale = Math.Clamp(viewport.Scale, 1e-7, 1e7); _pendingFit = false; _autoFit = false; InvalidateScene(true);
    }
    private void NotifyViewport() => ViewportChanged?.Invoke(this, GetViewport());

    public void FitToContent() => FitEntries(_entries, keepAutoFit: true, notifyViewport: false);

    public void FitToSelection()
    {
        var selected = _entries.Where(e => _focused.Contains(e.Path.Id) && e.Path.Kind != ScenePathKind.Rapid).ToArray();
        if (selected.Length > 0) FitEntries(selected, keepAutoFit: false, notifyViewport: true);
    }

    private void FitEntries(ReadOnlySpan<CachedPath> entries, bool keepAutoFit, bool notifyViewport)
    {
        if (_canvas.ActualWidth < 10 || _canvas.ActualHeight < 10) { _pendingFit = true; _autoFit = keepAutoFit; return; }
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var hasAny = false;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (!entry.HasBounds) continue;
            if (entry.MinX < minX) minX = entry.MinX;
            if (entry.MinY < minY) minY = entry.MinY;
            if (entry.MaxX > maxX) maxX = entry.MaxX;
            if (entry.MaxY > maxY) maxY = entry.MaxY;
            hasAny = true;
        }
        if (!hasAny) { _pendingFit = true; _autoFit = keepAutoFit; InvalidateScene(true); return; }
        _referenceX = minX;
        _referenceY = minY;
        var spanX = Math.Max(maxX - minX, 1);
        var spanY = Math.Max(maxY - minY, 1);
        var sidePadding = Math.Clamp(Math.Min(_canvas.ActualWidth, _canvas.ActualHeight) * .08, 16, 48);
        var topPadding = Math.Clamp(_canvas.ActualHeight * .06, 16, 36);
        // Reserve bottom breathing room for the floating legend bar (~40 DIP) plus the G54 origin label below minY (~22 DIP).
        var bottomPadding = _canvas.ActualHeight > 220 ? Math.Max(topPadding + 44, 74) : topPadding + 24;
        var availW = Math.Max(20, _canvas.ActualWidth - sidePadding * 2);
        var availH = Math.Max(20, _canvas.ActualHeight - topPadding - bottomPadding);
        _scale = Math.Clamp(Math.Min(availW / spanX, availH / spanY), 1e-7, 1e7);
        _centerX = (maxX - minX) / 2;
        _centerY = (maxY - minY) / 2 - (bottomPadding - topPadding) / (2 * _scale);
        _pendingFit = false;
        _autoFit = keepAutoFit;
        InvalidateScene(true);
        if (notifyViewport) NotifyViewport();
    }

    private Vector2 Screen(ScenePoint p) => new(
        (float)((p.X - _referenceX - _centerX) * _scale + _canvas.ActualWidth / 2),
        (float)(_canvas.ActualHeight / 2 - (p.Y - _referenceY - _centerY) * _scale));
    private ScenePoint World(double x, double y) => new(
        (x - _canvas.ActualWidth / 2) / _scale + _centerX + _referenceX,
        (_canvas.ActualHeight / 2 - y) / _scale + _centerY + _referenceY);

    private bool IsVisible(ScenePath path) => path.Kind switch
    {
        ScenePathKind.Source or ScenePathKind.Stock => ShowSource,
        ScenePathKind.Finished => ShowFinished,
        ScenePathKind.Rapid => ShowRapid,
        ScenePathKind.Toolpath => ShowToolpaths,
        _ => true
    };

    private static CanvasRenderTarget? TryCreateRenderTarget(CanvasControl sender, float width, float height, float dpi)
    {
        if (!float.IsFinite(width) || !float.IsFinite(height) || !float.IsFinite(dpi) || width <= 0 || height <= 0 || dpi <= 0)
            return null;
        try
        {
            return new CanvasRenderTarget(sender, width, height, dpi);
        }
        catch (Exception error) when (error is COMException or OutOfMemoryException or ArgumentException)
        {
            return null;
        }
    }

    private void Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_released || _canvas.ActualWidth <= 0 || _canvas.ActualHeight <= 0) return;
        if (_cacheWidth != _canvas.ActualWidth || _cacheHeight != _canvas.ActualHeight || _cacheDpi != sender.Dpi)
        {
            ReleaseDrawingCaches();
            _cacheWidth = _canvas.ActualWidth; _cacheHeight = _canvas.ActualHeight; _cacheDpi = sender.Dpi;
        }
        _staticImage ??= TryCreateRenderTarget(sender, (float)_cacheWidth, (float)_cacheHeight, _cacheDpi);
        var ds = args.DrawingSession;
        if (_staticImage is not null)
        {
            if (_staticDirty)
            {
                using var background = _staticImage.CreateDrawingSession();
                background.Clear(CanvasBackground);
                DrawStatic(background);
                _staticDirty = false;
            }
            ds.DrawImage(_staticImage);
        }
        else
        {
            ds.Clear(CanvasBackground);
            DrawStatic(ds);
        }
        if (_playbackFrame is not null)
        {
            _travelledImage ??= TryCreateRenderTarget(sender, (float)_cacheWidth, (float)_cacheHeight, _cacheDpi);
            if (_travelledImage is not null)
            {
                UpdateTravelledImage();
                ds.DrawImage(_travelledImage);
            }
            DrawPlayback(ds, _playbackFrame);
        }
        else if (_travelledImage is not null)
        {
            _travelledImage.Dispose();
            _travelledImage = null;
            ResetTravelled();
        }
    }

    private void DrawStatic(CanvasDrawingSession ds)
    {
        DrawGrid(ds);
        for (var pIdx = 0; pIdx < _renderOrder.Length; pIdx++)
        {
            var path = _renderOrder[pIdx].Path;
            if (path.Points.Count == 0 || !IsVisible(path)) continue;
            if (path.Points.Count == 1)
            {
                var point = Screen(path.Points[0]);
                if (float.IsFinite(point.X) && float.IsFinite(point.Y) && point.X >= 0 && point.X <= _canvas.ActualWidth && point.Y >= 0 && point.Y <= _canvas.ActualHeight)
                    ds.FillRectangle(point.X - 2f, point.Y - 2f, 4f, 4f, ResultColor(path.Kind, PlayedRapid));
                continue;
            }
            var focused = _focused.Contains(path.Id);
            var color = path.Kind switch
            {
                ScenePathKind.Stock => StockColor,
                ScenePathKind.Finished => FinishedColor,
                ScenePathKind.Rapid => RapidColor,
                ScenePathKind.Toolpath => ToolpathColor,
                _ => path.IsMachined ? SourceIncludedColor : SourceExcludedColor
            };
            if (focused) color = SignalColor;
            // Apply after focus styling so selecting an old result never makes it look current.
            color = ResultColor(path.Kind, color);
            var width = focused ? 2.6f : path.Kind switch
            {
                ScenePathKind.Toolpath => 1.8f,
                ScenePathKind.Finished => 1.5f,
                ScenePathKind.Stock => 1.4f,
                ScenePathKind.Rapid => 1.1f,
                _ => path.IsMachined ? 1.2f : 1.0f
            };
            var style = path.Kind switch
            {
                ScenePathKind.Source => _sourceDashed,
                ScenePathKind.Stock => _stockDashed,
                ScenePathKind.Rapid => _rapidDashed,
                _ => null
            };
            // Clip each segment in double precision before conversion to float; distant engineering
            // coordinates otherwise lose detail or overflow the GPU at extreme zoom levels.
            for (var i = 1; i < path.Points.Count; i++) DrawSegment(ds, path.Points[i - 1], path.Points[i], color, width, style);
            if (path.Kind == ScenePathKind.Toolpath && ShowDirections) DrawDirection(ds, path, color, focused);
        }
        DrawOrigin(ds);
        if (_entries.Length == 0)
        {
            var y = (float)_canvas.ActualHeight / 2;
            ds.DrawText(EmptyTitle, new Windows.Foundation.Rect(0, y - 42, _canvas.ActualWidth, 38), OrderTextColor, _emptyTitleFormat);
            ds.DrawText(EmptySubtitle, new Windows.Foundation.Rect(0, y + 4, _canvas.ActualWidth, 28), TickTextColor, _emptySubtitleFormat);
        }
    }

    private Color ResultColor(ScenePathKind kind, Color color) =>
        IsPlanStale && kind is ScenePathKind.Finished or ScenePathKind.Rapid or ScenePathKind.Toolpath
            ? Color.FromArgb((byte)Math.Round(color.A * .34), color.R, color.G, color.B)
            : color;

    private void DrawSegment(CanvasDrawingSession ds, ScenePoint a, ScenePoint b, Color color, float width, CanvasStrokeStyle? style)
    {
        var ax = (a.X - _referenceX - _centerX) * _scale + _canvas.ActualWidth / 2;
        var ay = _canvas.ActualHeight / 2 - (a.Y - _referenceY - _centerY) * _scale;
        var bx = (b.X - _referenceX - _centerX) * _scale + _canvas.ActualWidth / 2;
        var by = _canvas.ActualHeight / 2 - (b.Y - _referenceY - _centerY) * _scale;
        DrawScreenSegment(ds, ax, ay, bx, by, color, width, style);
    }

    private void DrawScreenSegment(CanvasDrawingSession ds, double ax, double ay, double bx, double by,
        Color color, float width, CanvasStrokeStyle? style)
    {
        if (!double.IsFinite(ax) || !double.IsFinite(ay) || !double.IsFinite(bx) || !double.IsFinite(by)) return;
        var dx = bx - ax; var dy = by - ay; var t0 = 0d; var t1 = 1d;
        bool Clip(double p, double q)
        {
            if (Math.Abs(p) < 1e-20) return q >= 0;
            var t = q / p;
            if (p < 0) { if (t > t1) return false; t0 = Math.Max(t0, t); }
            else { if (t < t0) return false; t1 = Math.Min(t1, t); }
            return true;
        }
        if (!Clip(-dx, ax + 10) || !Clip(dx, _canvas.ActualWidth + 10 - ax) ||
            !Clip(-dy, ay + 10) || !Clip(dy, _canvas.ActualHeight + 10 - ay)) return;
        ds.DrawLine(new Vector2((float)(ax + t0 * dx), (float)(ay + t0 * dy)),
            new Vector2((float)(ax + t1 * dx), (float)(ay + t1 * dy)), color, width, style);
    }

    private (double X, double Y) PlaybackScreen(NcPosition position) => (
        (position.X + (_playbackOrigin.X - _referenceX) - _centerX) * _scale + _canvas.ActualWidth / 2,
        _canvas.ActualHeight / 2 - (position.Y + (_playbackOrigin.Y - _referenceY) - _centerY) * _scale);

    private void DrawPlaybackSegment(CanvasDrawingSession ds, NcPosition a, NcPosition b, Color color, float width,
        CanvasStrokeStyle? style = null)
    {
        // Subtract the large CAD reference before adding the NC offset so small NC details survive.
        var start = PlaybackScreen(a); var end = PlaybackScreen(b);
        DrawScreenSegment(ds, start.X, start.Y, end.X, end.Y, color, width, style);
    }

    private bool MotionVisible(NcMotionKind kind) => kind == NcMotionKind.Rapid ? ShowRapid : ShowToolpaths;

    private void UpdateTravelledImage()
    {
        if (_travelledImage is null) return;
        var targetCount = _playbackFrame?.MotionIndex ?? 0;
        if (_completedMotionCount > targetCount) ResetTravelled();
        if (!_travelledDirty && _completedMotionCount == targetCount) return;
        using var ds = _travelledImage.CreateDrawingSession();
        if (_travelledDirty) { ds.Clear(Color.FromArgb(0, 0, 0, 0)); _travelledDirty = false; }
        if (_playbackProgram is null) return;
        // A seek or zoom may require rebuilding a large trail. Spread it over frames instead of
        // walking up to 500,000 motion blocks synchronously on the UI thread.
        var batchEnd = Math.Min(targetCount, _completedMotionCount + 6_000);
        for (; _completedMotionCount < batchEnd; _completedMotionCount++)
        {
            var motion = _playbackProgram.Motions[_completedMotionCount];
            if (!MotionVisible(motion.Kind)) continue;
            var rapid = motion.Kind == NcMotionKind.Rapid;
            NcPosition? previous = null;
            foreach (var point in motion.GetPreviewPoints())
            {
                if (previous is { } prior)
                {
                    var a = prior; var b = point;
                    if (a.X != b.X || a.Y != b.Y)
                    {
                        if (a.X > b.X || (a.X == b.X && a.Y > b.Y)) (a, b) = (b, a);
                        if (_travelledSegments.Add((a.X, a.Y, b.X, b.Y, rapid ? NcMotionKind.Rapid : NcMotionKind.Linear)))
                            DrawPlaybackSegment(ds, a, b, rapid ? PlayedRapid : PlayedLinear, rapid ? 1.5f : 2.2f, rapid ? _playedRapidDashed : null);
                    }
                }
                previous = point;
            }
        }
        if (_completedMotionCount < targetCount)
            DispatcherQueue.TryEnqueue(InvalidateCanvas);
    }

    private void DrawPlaybackMotion(CanvasDrawingSession ds, NcMotion motion, double progress, Color color, float width, CanvasStrokeStyle? style = null)
    {
        var count = Math.Max(1, motion.PreviewSegmentCount);
        var previous = motion.Start;
        var last = (int)Math.Ceiling(count * progress);
        for (var i = 1; i <= last; i++)
        {
            var point = motion.Sample(Math.Min(progress, (double)i / count));
            DrawPlaybackSegment(ds, previous, point, color, width, style);
            previous = point;
        }
    }

    private void DrawPlayback(CanvasDrawingSession ds, NcPlaybackFrame frame)
    {
        var motion = frame.Motion;
        var isRapid = motion.Kind == NcMotionKind.Rapid;
        var motionColor = isRapid ? PlayedRapid : PlayedLinear;
        if (MotionVisible(motion.Kind))
        {
            var remainingColor = Color.FromArgb(89, motionColor.R, motionColor.G, motionColor.B);
            DrawPlaybackMotion(ds, motion, 1, remainingColor, 3.5f);
            DrawPlaybackMotion(ds, motion, frame.MotionProgress, motionColor, isRapid ? 1.8f : 2.6f, isRapid ? _playedRapidDashed : null);
        }
        var point = PlaybackScreen(frame.Position);
        var rawRadius = _toolDiameter * _scale / 2;
        var maxRadius = Math.Min(16384d, Math.Max(_canvas.ActualWidth, _canvas.ActualHeight) * 2 + 128);
        var radius = double.IsFinite(rawRadius) ? Math.Clamp(rawRadius, 0, maxRadius) : 0;
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
            point.X + radius < -8 || point.X - radius > _canvas.ActualWidth + 8 ||
            point.Y + radius < -8 || point.Y - radius > _canvas.ActualHeight + 8) return;
        var center = new Vector2((float)point.X, (float)point.Y);
        var headStroke = isRapid ? PlayedRapid : SignalColor;
        var headFill = isRapid ? CutterRapidFill : CutterCutFill;
        if (radius > 0)
        {
            ds.FillCircle(center, (float)radius, headFill);
            if (isRapid)
                ds.DrawCircle(center, (float)radius, headStroke, 2.0f, _playedRapidDashed);
            else
                ds.DrawCircle(center, (float)radius, headStroke, 2.0f);
        }
        // The center stays readable even when the physical tool diameter is subpixel.
        if (point.X >= -8 && point.X <= _canvas.ActualWidth + 8 && point.Y >= -8 && point.Y <= _canvas.ActualHeight + 8)
        {
            ds.DrawLine(center - new Vector2(7f, 0), center + new Vector2(7f, 0), headStroke, 1.2f);
            ds.DrawLine(center - new Vector2(0, 7f), center + new Vector2(0, 7f), headStroke, 1.2f);
            ds.FillRectangle(center.X - 2f, center.Y - 2f, 4f, 4f, CarbonInk);
            ds.DrawRectangle(center.X - 2f, center.Y - 2f, 4f, 4f, headStroke, 1.0f);
        }
    }

    private void DrawGrid(CanvasDrawingSession ds)
    {
        var target = 90 / _scale;
        var power = Math.Pow(10, Math.Floor(Math.Log10(target)));
        var norm = target / power;
        var step = (norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 5 ? 5 : 10) * power;
        var bottomLeft = World(0, _canvas.ActualHeight);
        var topRight = World(_canvas.ActualWidth, 0);
        var startX = Math.Floor((bottomLeft.X - Origin.X) / step) * step;
        var startY = Math.Floor((bottomLeft.Y - Origin.Y) / step) * step;
        var width = (float)_canvas.ActualWidth;
        var height = (float)_canvas.ActualHeight;

        if (step * _scale >= 80.0)
        {
            var halfStep = step * 0.5;
            for (var i = 0; i < 302; i++)
            {
                var x = startX - halfStep + i * step;
                if (x > topRight.X - Origin.X) break;
                var sx = Screen(new ScenePoint(x + Origin.X, bottomLeft.Y)).X;
                if (sx >= 0 && sx <= width)
                    ds.DrawLine(sx, 0, sx, height, GridMinorColor, 1.0f);
            }
            for (var i = 0; i < 302; i++)
            {
                var y = startY - halfStep + i * step;
                if (y > topRight.Y - Origin.Y) break;
                var sy = Screen(new ScenePoint(bottomLeft.X, y + Origin.Y)).Y;
                if (sy >= 0 && sy <= height)
                    ds.DrawLine(0, sy, width, sy, GridMinorColor, 1.0f);
            }
        }

        for (var i = 0; i < 300; i++)
        {
            var x = startX + i * step; if (x > topRight.X - Origin.X) break;
            var sx = Screen(new ScenePoint(x + Origin.X, bottomLeft.Y)).X;
            ds.DrawLine(sx, 0, sx, height, GridMajorColor, 1.0f);
        }
        for (var i = 0; i < 300; i++)
        {
            var y = startY + i * step; if (y > topRight.Y - Origin.Y) break;
            var sy = Screen(new ScenePoint(bottomLeft.X, y + Origin.Y)).Y;
            ds.DrawLine(0, sy, width, sy, GridMajorColor, 1.0f);
        }

        var originScreen = Screen(Origin);
        if (float.IsFinite(originScreen.X) && originScreen.X >= 0 && originScreen.X <= width)
            ds.DrawLine(originScreen.X, 0, originScreen.X, height, OriginAxisColor, 1.0f);
        if (float.IsFinite(originScreen.Y) && originScreen.Y >= 0 && originScreen.Y <= height)
            ds.DrawLine(0, originScreen.Y, width, originScreen.Y, OriginAxisColor, 1.0f);

        for (var i = 0; i < 300; i++)
        {
            var x = startX + i * step; if (x > topRight.X - Origin.X) break;
            var sx = Screen(new ScenePoint(x + Origin.X, bottomLeft.Y)).X;
            ds.DrawText(NumberInputNormalizer.FormatGridLabel(x), sx + 4, 6, TickTextColor, _labelFormat);
        }
        for (var i = 0; i < 300; i++)
        {
            var y = startY + i * step; if (y > topRight.Y - Origin.Y) break;
            var sy = Screen(new ScenePoint(bottomLeft.X, y + Origin.Y)).Y;
            ds.DrawText(NumberInputNormalizer.FormatGridLabel(y), 8, sy + 2, TickTextColor, _labelFormat);
        }
    }

    private void DrawDirection(CanvasDrawingSession ds, ScenePath path, Color color, bool focused)
    {
        var start = Screen(path.Points[0]);
        if (start.X >= -20 && start.Y >= -20 && start.X <= _canvas.ActualWidth + 20 && start.Y <= _canvas.ActualHeight + 20)
        {
            ds.FillRectangle(start.X - 2f, start.Y - 2f, 4f, 4f, color);
            if (path.Order > 0)
            {
                var orderText = path.Order.ToString("D2", CultureInfo.InvariantCulture);
                var boxW = Math.Max(20f, orderText.Length * 7f + 8f);
                const float boxH = 16f;
                var boxX = start.X + 6f;
                var boxY = start.Y - 19f;
                var tagBg = ResultColor(path.Kind, CarbonInk);
                var tagFg = ResultColor(path.Kind, focused ? SignalColor : OrderTextColor);
                ds.FillRectangle(boxX, boxY, boxW, boxH, tagBg);
                ds.DrawRectangle(boxX, boxY, boxW, boxH, color, 1.0f);
                ds.DrawText(orderText, new Windows.Foundation.Rect(boxX, boxY, boxW, boxH), tagFg, _tagFormat);
            }
        }
        var lengths = new double[path.Points.Count - 1]; var total = 0d;
        for (var i = 0; i < lengths.Length; i++) { var a = path.Points[i]; var b = path.Points[i + 1]; lengths[i] = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2)); total += lengths[i]; }
        var target = total * .36;
        for (var i = 0; i < lengths.Length; i++)
        {
            if (target > lengths[i] || lengths[i] < 1e-12) { target -= lengths[i]; continue; }
            var a = path.Points[i]; var b = path.Points[i + 1]; var t = target / lengths[i];
            var mid = Screen(new ScenePoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
            if (mid.X < -20 || mid.Y < -20 || mid.X > _canvas.ActualWidth + 20 || mid.Y > _canvas.ActualHeight + 20) return;
            var direction = Vector2.Normalize(new Vector2((float)(b.X - a.X), (float)(a.Y - b.Y)));
            if (!float.IsFinite(direction.X) || !float.IsFinite(direction.Y)) return;
            var normal = new Vector2(-direction.Y, direction.X);
            var tip = mid + direction * 7f;
            var leftWing = mid - direction * 7f + normal * 4.5f;
            var rightWing = mid - direction * 7f - normal * 4.5f;
            using var builder = new CanvasPathBuilder(ds.Device);
            builder.BeginFigure(leftWing);
            builder.AddLine(tip);
            builder.AddLine(rightWing);
            builder.EndFigure(CanvasFigureLoop.Open);
            using var chevron = CanvasGeometry.CreatePath(builder);
            ds.DrawGeometry(chevron, color, 1.8f, _solidMiter);
            return;
        }
    }

    private void DrawOrigin(CanvasDrawingSession ds)
    {
        if (_entries.Length > 0)
        {
            var origin = Screen(Origin);
            if (origin.X > -30 && origin.Y > -30 && origin.X < _canvas.ActualWidth + 30 && origin.Y < _canvas.ActualHeight + 30)
            {
                ds.DrawLine(origin - new Vector2(10f, 0), origin + new Vector2(10f, 0), CrosshairColor, 1.0f);
                ds.DrawLine(origin - new Vector2(0, 10f), origin + new Vector2(0, 10f), CrosshairColor, 1.0f);
                using var diamondBuilder = new CanvasPathBuilder(ds.Device);
                diamondBuilder.BeginFigure(origin + new Vector2(0, -5f));
                diamondBuilder.AddLine(origin + new Vector2(5f, 0));
                diamondBuilder.AddLine(origin + new Vector2(0, 5f));
                diamondBuilder.AddLine(origin + new Vector2(-5f, 0));
                diamondBuilder.EndFigure(CanvasFigureLoop.Closed);
                using var diamond = CanvasGeometry.CreatePath(diamondBuilder);
                ds.DrawGeometry(diamond, SignalColor, 1.5f, _solidMiter);
                ds.DrawText(OriginLabel + " │ 0, 0", origin + new Vector2(12f, 6f), OriginLabelColor, _labelFormat);
            }
        }

        var marker = new Vector2(28f, (float)_canvas.ActualHeight - 28f);
        var xEnd = marker + new Vector2(28f, 0);
        var yEnd = marker + new Vector2(0, -28f);
        ds.DrawLine(marker, xEnd, UcsAxisXColor, 2.0f);
        ds.DrawLine(marker, yEnd, UcsAxisYColor, 2.0f);

        using (var xArrowBuilder = new CanvasPathBuilder(ds.Device))
        {
            xArrowBuilder.BeginFigure(xEnd + new Vector2(-5f, -3f));
            xArrowBuilder.AddLine(xEnd);
            xArrowBuilder.AddLine(xEnd + new Vector2(-5f, 3f));
            xArrowBuilder.EndFigure(CanvasFigureLoop.Open);
            using var xArrow = CanvasGeometry.CreatePath(xArrowBuilder);
            ds.DrawGeometry(xArrow, UcsAxisXColor, 1.6f, _solidMiter);
        }
        using (var yArrowBuilder = new CanvasPathBuilder(ds.Device))
        {
            yArrowBuilder.BeginFigure(yEnd + new Vector2(-3f, 5f));
            yArrowBuilder.AddLine(yEnd);
            yArrowBuilder.AddLine(yEnd + new Vector2(3f, 5f));
            yArrowBuilder.EndFigure(CanvasFigureLoop.Open);
            using var yArrow = CanvasGeometry.CreatePath(yArrowBuilder);
            ds.DrawGeometry(yArrow, UcsAxisYColor, 1.6f, _solidMiter);
        }

        ds.FillRectangle(marker.X - 1.5f, marker.Y - 1.5f, 3f, 3f, CrosshairColor);
        ds.DrawText("X", marker + new Vector2(33f, -7f), CrosshairColor, _labelFormat);
        ds.DrawText("Y", marker + new Vector2(-4f, -45f), CrosshairColor, _labelFormat);

        var unitRect = new Windows.Foundation.Rect(0, _canvas.ActualHeight - 24, Math.Max(0, _canvas.ActualWidth - 12), 18);
        ds.DrawText("UNIT │ MM", unitRect, TickTextColor, _rightLabelFormat);
    }

    private void Wheel(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas);
        Zoom(p.Position.X, p.Position.Y, Math.Pow(1.12, p.Properties.MouseWheelDelta / 120d));
        e.Handled = true;
    }
    private void Zoom(double x, double y, double factor)
    {
        var before = World(x, y);
        _scale = Math.Clamp(_scale * factor, 1e-7, 1e7);
        var after = World(x, y);
        _centerX += before.X - after.X; _centerY += before.Y - after.Y;
        _autoFit = false;
        InvalidateScene(true);
        NotifyViewport();
    }
    private void Pressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        var p = e.GetCurrentPoint(_canvas);
        if (p.Properties.IsMiddleButtonPressed || p.Properties.IsRightButtonPressed)
        { _dragging = true; _lastPointer = p.Position; _canvas.CapturePointer(e.Pointer); e.Handled = true; return; }
        if (!p.Properties.IsLeftButtonPressed) return;
        var hit = HitTest(p.Position.X, p.Position.Y);
        if (hit is not null) ContourPicked?.Invoke(this, new ContourPickedEventArgs(hit, (e.KeyModifiers & VirtualKeyModifiers.Control) != 0));
        e.Handled = true;
    }
    private void Moved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;
        if (_dragging)
        { _autoFit = false; _centerX -= (p.X - _lastPointer.X) / _scale; _centerY += (p.Y - _lastPointer.Y) / _scale; _lastPointer = p; InvalidateScene(true); }
        CoordinateChanged?.Invoke(this, World(p.X, p.Y));
    }
    private void Released(object sender, PointerRoutedEventArgs e)
    {
        var wasDragging = _dragging;
        _dragging = false;
        _canvas.ReleasePointerCapture(e.Pointer);
        if (wasDragging) NotifyViewport();
    }

    private string? HitTest(double x, double y)
    {
        // Test contour edges first so clicking parts/holes inside a motherboard
        // selects them instead of always hitting the motherboard interior.
        var best = 9d * 9d;
        var world = World(x, y);
        var worldTolerance = (9d + 1e-3) / _scale;
        var canRejectByBounds = double.IsFinite(world.X) && double.IsFinite(world.Y) && double.IsFinite(worldTolerance);
        string? id = null;

        for (var eIdx = 0; eIdx < _entries.Length; eIdx++)
        {
            var entry = _entries[eIdx];
            var path = entry.Path;
            if (!entry.HasBounds || path.Points.Count < 2 || path.Kind == ScenePathKind.Rapid || !IsVisible(path))
                continue;

            if (canRejectByBounds &&
                (world.X < entry.MinX - worldTolerance || world.X > entry.MaxX + worldTolerance ||
                 world.Y < entry.MinY - worldTolerance || world.Y > entry.MaxY + worldTolerance))
                continue;

            for (var i = 1; i < path.Points.Count; i++)
            {
                var a = Screen(path.Points[i - 1]);
                var b = Screen(path.Points[i]);
                var dx = (double)b.X - a.X;
                var dy = (double)b.Y - a.Y;
                if (!double.IsFinite(dx) || !double.IsFinite(dy)) continue;
                var length = dx * dx + dy * dy;
                var t = length < 1e-20 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / length, 0, 1);
                var ex = x - a.X - t * dx;
                var ey = y - a.Y - t * dy;
                var distance = ex * ex + ey * ey;
                if (distance < best)
                {
                    best = distance;
                    id = path.Id;
                    if (canRejectByBounds)
                        worldTolerance = (Math.Sqrt(best) + 1e-3) / _scale;
                }
            }
        }
        if (id is not null) return id;

        for (var eIdx = 0; eIdx < _entries.Length; eIdx++)
        {
            var entry = _entries[eIdx];
            var path = entry.Path;
            if (!entry.HasBounds || !path.HitTestInterior || path.Kind == ScenePathKind.Rapid || !IsVisible(path))
                continue;

            if (canRejectByBounds &&
                (world.X < entry.MinX || world.X > entry.MaxX ||
                 world.Y < entry.MinY || world.Y > entry.MaxY))
                continue;

            if (ContainsPoint(path.Points, world)) return path.Id;
        }

        return null;
    }

    private static bool ContainsPoint(IReadOnlyList<ScenePoint> polygon, ScenePoint point)
    {
        if (polygon.Count < 3) return false;
        var inside = false;
        var previous = polygon[^1];
        foreach (var current in polygon)
        {
            if ((current.Y > point.Y) != (previous.Y > point.Y) &&
                point.X < (previous.X - current.X) * (point.Y - current.Y) /
                    (previous.Y - current.Y) + current.X)
                inside = !inside;
            previous = current;
        }
        return inside;
    }

    private void Keyboard(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.F:
                FitToContent();
                AutoFitReset?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;
            case VirtualKey.Add:
            case VirtualKey.GamepadRightTrigger:
            case KeyOemPlus:
                Zoom(_canvas.ActualWidth / 2, _canvas.ActualHeight / 2, 1.25);
                e.Handled = true;
                return;
            case VirtualKey.Subtract:
            case KeyOemMinus:
                Zoom(_canvas.ActualWidth / 2, _canvas.ActualHeight / 2, .8);
                e.Handled = true;
                return;
            case VirtualKey.Left:
                _centerX -= 40 / _scale;
                break;
            case VirtualKey.Right:
                _centerX += 40 / _scale;
                break;
            case VirtualKey.Up:
                _centerY += 40 / _scale;
                break;
            case VirtualKey.Down:
                _centerY -= 40 / _scale;
                break;
            default:
                return;
        }
        _autoFit = false;
        InvalidateScene(true);
        NotifyViewport();
        e.Handled = true;
    }

    public void ReleaseResources()
    {
        if (_released) return;
        _released = true;
        _canvas.CreateResources -= Canvas_CreateResources;
        _canvas.Draw -= Draw;
        _canvas.SizeChanged -= Canvas_SizeChanged;
        _canvas.PointerWheelChanged -= Wheel;
        _canvas.PointerPressed -= Pressed;
        _canvas.PointerMoved -= Moved;
        _canvas.PointerReleased -= Released;
        _canvas.PointerCaptureLost -= Canvas_PointerCaptureLost;
        Unloaded -= CadCanvas_Unloaded;
        KeyDown -= Keyboard;
        ReleaseDrawingCaches();
        _canvas.RemoveFromVisualTree();
        _labelFormat.Dispose();
        _rightLabelFormat.Dispose();
        _tagFormat.Dispose();
        _emptyTitleFormat.Dispose();
        _emptySubtitleFormat.Dispose();
        _sourceDashed.Dispose();
        _stockDashed.Dispose();
        _rapidDashed.Dispose();
        _playedRapidDashed.Dispose();
        _solidMiter.Dispose();
    }
}
