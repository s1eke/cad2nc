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

public sealed partial class CadCanvas
{
    public CanvasViewport GetViewport() => new(_centerX + _referenceX, _centerY + _referenceY, _scale);
    public void RestoreViewport(CanvasViewport viewport)
    {
        if (!double.IsFinite(viewport.CenterX) || !double.IsFinite(viewport.CenterY) || !double.IsFinite(viewport.Scale) || viewport.Scale <= 0) return;
        _centerX = viewport.CenterX - _referenceX; _centerY = viewport.CenterY - _referenceY;
        _scale = Math.Clamp(viewport.Scale, 1e-7, 1e7); _pendingFit = false; _autoFit = false; InvalidateScene(true);
    }
    private void NotifyViewport() => ViewportChanged?.Invoke(this, GetViewport());

    public void FitToContent() => FitEntries(_entries, keepAutoFit: true, notifyViewport: false);

    public bool FitToCuttingArea()
    {
        var cutting = _entries.Where(e => e.IsCutting).ToArray();
        if (cutting.Length == 0) return false;
        FitEntries(cutting, keepAutoFit: false, notifyViewport: true);
        return true;
    }

    public void FitToSelection()
    {
        var selected = _entries.Where(e => e.Path.IsFocused(_focused) && e.Path.Kind != ScenePathKind.Rapid).ToArray();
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
        if (hit is not null) ContourPicked?.Invoke(this, hit.Pick((e.KeyModifiers & VirtualKeyModifiers.Control) != 0));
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

    private ScenePath? HitTest(double x, double y)
    {
        // Test contour edges first so clicking parts/holes inside a motherboard
        // selects them instead of always hitting the motherboard interior.
        var best = 9d * 9d;
        var world = World(x, y);
        var worldTolerance = (9d + 1e-3) / _scale;
        var canRejectByBounds = double.IsFinite(world.X) && double.IsFinite(world.Y) && double.IsFinite(worldTolerance);
        ScenePath? hit = null;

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
                    hit = path;
                    if (canRejectByBounds)
                        worldTolerance = (Math.Sqrt(best) + 1e-3) / _scale;
                }
            }
        }
        if (hit is not null) return hit;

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

            if (ContainsPoint(path.Points, world)) return path;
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
}
