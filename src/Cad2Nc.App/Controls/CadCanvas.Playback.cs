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
}
