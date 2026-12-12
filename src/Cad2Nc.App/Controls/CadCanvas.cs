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

/// <summary>GPU rendered 2D inspection view. CAD coordinates remain doubles until viewport conversion.</summary>
public sealed partial class CadCanvas : UserControl
{

    private readonly CanvasControl _canvas = new();
    private CachedPath[] _entries = [];
    private CachedPath[] _renderOrder = [];
    private HashSet<string> _focused = [];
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
            var entry = entries[i] = CachedPath.Create(paths[i]);
            if (!entry.HasBounds) continue;
            if (entry.MinX < sceneMinX) sceneMinX = entry.MinX;
            if (entry.MinY < sceneMinY) sceneMinY = entry.MinY;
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
        var updated = ids.ToHashSet(StringComparer.Ordinal);
        if (_focused.SetEquals(updated)) return;
        _focused = updated;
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
        _renderOrder = [.. _entries.OrderBy(e => e.Path.Kind).ThenBy(e => e.Path.IsFocused(_focused))];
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
