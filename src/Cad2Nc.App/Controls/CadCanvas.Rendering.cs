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
        // Pad for direction arrows and order labels which extend past a path's own bounds.
        const double margin = 64;
        var lower = World(-margin, _canvas.ActualHeight + margin);
        var upper = World(_canvas.ActualWidth + margin, -margin);
        for (var pIdx = 0; pIdx < _renderOrder.Length; pIdx++)
        {
            ref readonly var entry = ref _renderOrder[pIdx];
            if (!entry.Intersects(lower, upper)) continue;
            var path = entry.Path;
            if (path.Points.Count == 0 || !IsVisible(path)) continue;
            if (path.Points.Count == 1)
            {
                var point = Screen(path.Points[0]);
                if (float.IsFinite(point.X) && float.IsFinite(point.Y) && point.X >= 0 && point.X <= _canvas.ActualWidth && point.Y >= 0 && point.Y <= _canvas.ActualHeight)
                    ds.FillRectangle(point.X - 2f, point.Y - 2f, 4f, 4f, ResultColor(path.Kind, PlayedRapid));
                continue;
            }
            var focused = path.IsFocused(_focused);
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
                ScenePathKind.Toolpath or ScenePathKind.Finished when IsPlanStale => _stockDashed,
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
}
