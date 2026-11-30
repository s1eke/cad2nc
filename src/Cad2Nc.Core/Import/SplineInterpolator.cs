using ACadSharp.Entities;
using CSMath;

namespace Cad2Nc.Core;

/// <summary>
/// Evaluates rational NURBS splines with analytic second-derivative chord bounds
/// and interpolates open and closed fit-point splines in linear time.
/// </summary>
internal sealed class SplineInterpolator(CadEntityFlattener owner)
{
    private readonly record struct Homogeneous(CadVector A, double W)
    {
        public static Homogeneous operator +(Homogeneous a, Homogeneous b) => new(a.A + b.A, a.W + b.W);
        public static Homogeneous operator -(Homogeneous a, Homogeneous b) => new(a.A - b.A, a.W - b.W);
        public static Homogeneous operator *(Homogeneous a, double s) => new(a.A * s, a.W * s);
    }

    public List<CadVector> SplinePoints(Spline spline, CadTransform transform)
    {
        if (spline.ControlPoints.Count == 0 && spline.FitPoints.Count > 0)
        {
            var interpolated = InterpolateFitSpline(spline, transform);
            if (interpolated is null) return [];
            spline = interpolated;
        }
        if (spline.Knots.Count == 0 && spline.Degree >= 1 && spline.Degree <= 32 && spline.ControlPoints.Count > spline.Degree)
        {
            owner.CheckControlCount(spline.ControlPoints.Count);
            spline = (Spline)spline.Clone();
            var intervals = spline.ControlPoints.Count - spline.Degree;
            spline.Knots.AddRange(Enumerable.Repeat(0.0, spline.Degree + 1));
            for (var i = 1; i < intervals; i++) spline.Knots.Add((double)i / intervals);
            spline.Knots.AddRange(Enumerable.Repeat(1.0, spline.Degree + 1));
        }
        var count = spline.ControlPoints.Count;
        var degree = spline.Degree;
        var knots = spline.Knots;
        owner.CheckControlCount(count);
        if (degree < 1 || degree > 32 || count <= degree || knots.Count != count + degree + 1)
            throw new CadImportException("SPLINE has invalid degree, knots, or control points.");
        if (knots.Any(v => !double.IsFinite(v)) || knots.Zip(knots.Skip(1)).Any(p => p.First > p.Second))
            throw new CadImportException("SPLINE knots are invalid.");
        if (spline.Weights.Count != 0 && spline.Weights.Count != count)
            throw new CadImportException("SPLINE weight count is invalid.");
        var weights = Enumerable.Range(0, count).Select(i => spline.Weights.Count == 0 ? 1.0 : spline.Weights[i]).ToArray();
        if (weights.Any(w => !double.IsFinite(w) || w <= 0))
            throw new CadImportException("SPLINE requires finite positive rational weights.");
        var controls = spline.ControlPoints.Select(p => transform.Point(CadVector.From(p))).ToArray();
        owner.ValidateBounds(controls);
        var result = new List<CadVector>();
        for (var span = degree; span < count; span++)
        {
            owner.CancellationToken.ThrowIfCancellationRequested();
            var left = knots[span];
            var right = knots[span + 1];
            if (right <= left) continue;
            var origin = controls[span - degree];
            var h = Enumerable.Range(span - degree, degree + 1)
                .Select(i => new Homogeneous((controls[i] - origin) * weights[i], weights[i]))
                .ToArray();
            var d1 = new Homogeneous[degree];
            for (var j = 0; j < degree; j++)
            {
                var i = span - degree + j;
                var denominator = knots[i + degree + 1] - knots[i + 1];
                d1[j] = denominator > 0 ? (h[j + 1] - h[j]) * (degree / denominator) : default;
            }
            var d2 = new Homogeneous[Math.Max(0, degree - 1)];
            for (var j = 0; j < degree - 1; j++)
            {
                var i = span - degree + j;
                var denominator = knots[i + degree + 1] - knots[i + 2];
                d2[j] = denominator > 0 ? (d1[j + 1] - d1[j]) * ((degree - 1) / denominator) : default;
            }
            var wmin = h.Min(p => p.W);
            var a0 = h.Max(p => p.A.Length);
            var a1 = d1.Max(p => p.A.Length);
            var w1 = d1.Max(p => Math.Abs(p.W));
            var a2 = d2.Length == 0 ? 0 : d2.Max(p => p.A.Length);
            var w2 = d2.Length == 0 ? 0 : d2.Max(p => Math.Abs(p.W));
            // Convex-hull derivative bound: chord error <= max|C''| * dt² / 8.
            // This cannot miss a narrow loop between samples, unlike midpoint-only flattening.
            var secondDerivativeBound = a2 / wmin + a0 * w2 / (wmin * wmin) +
                2 * a1 * w1 / (wmin * wmin) + 2 * a0 * w1 * w1 / (wmin * wmin * wmin);
            var required = Math.Ceiling((right - left) * Math.Sqrt(secondDerivativeBound / (8 * owner.CurveTolerance)));
            if (!double.IsFinite(required) || required > owner.Options.Limits.MaxEntityVertices)
                CadEntityFlattener.ThrowResourceLimit("SPLINE exceeds the adaptive flattened vertices resource limit.");
            var segments = Math.Max(1, (int)required);
            owner.CheckPendingVertices(result.Count + segments + 1);
            for (var step = 0; step <= segments; step++)
            {
                owner.CancellationToken.ThrowIfCancellationRequested();
                var t = left + (right - left) * step / segments;
                var work = (Homogeneous[])h.Clone();
                for (var r = 1; r <= degree; r++)
                for (var j = degree; j >= r; j--)
                {
                    var i = span - degree + j;
                    var denominator = knots[i + degree - r + 1] - knots[i];
                    var alpha = denominator == 0 ? 0 : (t - knots[i]) / denominator;
                    work[j] = work[j - 1] * (1 - alpha) + work[j] * alpha;
                }
                var value = work[degree];
                if (!(value.W > 0)) throw new CadImportException("SPLINE evaluation produced an invalid weight.");
                var point = value.A * (1 / value.W) + origin;
                if (step == 0 && result.Count > 0)
                {
                    if ((point - result[^1]).Length > owner.CurveTolerance)
                        throw new CadImportException("SPLINE has a discontinuous knot span; joining it would invent a machining segment.");
                    continue;
                }
                result.Add(point);
            }
        }
        return result;
    }

    private Spline? InterpolateFitSpline(Spline source, CadTransform transform)
    {
        var rawPoints = source.FitPoints.Select(CadVector.From).ToArray();
        if (rawPoints.Length == 0) return null;
        owner.ValidateBounds(rawPoints.Select(transform.Point));

        var deduped = new List<CadVector>(rawPoints.Length);
        var collapsed = 0;
        foreach (var p in rawPoints)
        {
            if (deduped.Count > 0 && (p - deduped[^1]).Length <= 1e-12)
            {
                collapsed++;
                continue;
            }
            deduped.Add(p);
        }
        if (collapsed > 0) owner.RecordSplineFitDeduplicated(collapsed);

        if (source.IsClosed)
            return InterpolateClosedFitSpline(source, deduped);

        var count = deduped.Count;
        if (count < 2) return null;
        var points = deduped;
        if ((long)(count - 1) * 3 + 1 > owner.Options.Limits.MaxEntityVertices)
            CadEntityFlattener.ThrowResourceLimit("Fit-point SPLINE exceeds the control vertex resource limit.");
        var widths = new double[count - 1];
        var total = 0.0;
        for (var i = 0; i < widths.Length; i++)
        {
            widths[i] = (points[i + 1] - points[i]).Length;
            if (!double.IsFinite(widths[i]) || widths[i] <= 1e-12)
                throw new CadImportException("SPLINE has coincident or invalid consecutive fit points.");
            total += widths[i];
        }
        for (var i = 0; i < widths.Length; i++) widths[i] /= total;
        var lower = new double[count];
        var diagonal = new double[count];
        var upper = new double[count];
        var right = new CadVector[count];
        // Fit-only DXF splines use chord-length parameterization and a cubic interpolant.
        // When both endpoint tangent directions exist, constrain them using the
        // total-chord-length magnitude rule.
        var start = CadVector.From(source.StartTangent);
        var end = CadVector.From(source.EndTangent);
        if (new[] { start.X, start.Y, start.Z, end.X, end.Y, end.Z }.Any(v => !double.IsFinite(v)))
            throw new CadImportException("SPLINE endpoint tangent is invalid.");
        var constrained = start.Length > 1e-12 && end.Length > 1e-12;
        if (constrained)
        {
            start = start.Normalized() * total;
            end = end.Normalized() * total;
            diagonal[0] = 2 * widths[0];
            upper[0] = widths[0];
            right[0] = ((points[1] - points[0]) * (1 / widths[0]) - start) * 6;
            lower[^1] = widths[^1];
            diagonal[^1] = 2 * widths[^1];
            right[^1] = (end - (points[^1] - points[^2]) * (1 / widths[^1])) * 6;
        }
        else
        {
            diagonal[0] = 1;
            diagonal[^1] = 1;
        }
        for (var i = 1; i < count - 1; i++)
        {
            lower[i] = widths[i - 1];
            diagonal[i] = 2 * (widths[i - 1] + widths[i]);
            upper[i] = widths[i];
            right[i] = ((points[i + 1] - points[i]) * (1 / widths[i]) - (points[i] - points[i - 1]) * (1 / widths[i - 1])) * 6;
        }
        // Thomas solve: linear time and memory, unlike a dense global interpolation matrix.
        for (var i = 1; i < count; i++)
        {
            owner.CancellationToken.ThrowIfCancellationRequested();
            var ratio = lower[i] / diagonal[i - 1];
            diagonal[i] -= ratio * upper[i - 1];
            right[i] -= right[i - 1] * ratio;
            if (!(diagonal[i] > 0) || !double.IsFinite(diagonal[i]))
                throw new CadImportException("Fit-point SPLINE interpolation is singular.");
        }
        var second = new CadVector[count];
        second[^1] = right[^1] * (1 / diagonal[^1]);
        for (var i = count - 2; i >= 0; i--)
            second[i] = (right[i] - second[i + 1] * upper[i]) * (1 / diagonal[i]);
        return BuildCubicBezierSpline(source.Flags & ~SplineFlags.Rational, points, count - 1, widths, second, closed: false);
    }

    private Spline? InterpolateClosedFitSpline(Spline source, List<CadVector> dedupedPoints)
    {
        var n = dedupedPoints.Count;
        if (n > 1 && (dedupedPoints[0] - dedupedPoints[n - 1]).Length <= 1e-12) n--;
        if (n < 3) return null;
        if ((long)n * 3 + 1 > owner.Options.Limits.MaxEntityVertices)
            CadEntityFlattener.ThrowResourceLimit("Fit-point SPLINE exceeds the control vertex resource limit.");
        var widths = new double[n];
        var total = 0.0;
        for (var i = 0; i < n; i++)
        {
            widths[i] = (dedupedPoints[(i + 1) % n] - dedupedPoints[i]).Length;
            if (!double.IsFinite(widths[i]) || widths[i] <= 1e-12)
                throw new CadImportException("SPLINE has coincident or invalid consecutive fit points.");
            total += widths[i];
        }
        for (var i = 0; i < n; i++) widths[i] /= total;

        // Solve the strictly diagonally dominant cyclic tridiagonal C2 system via Sherman-Morrison.
        var lower = new double[n];
        var diagonal = new double[n];
        var upper = new double[n];
        var rhs = new CadVector[n];
        for (var i = 0; i < n; i++)
        {
            var prev = (i - 1 + n) % n;
            var next = (i + 1) % n;
            lower[i] = widths[prev];
            diagonal[i] = 2 * (widths[prev] + widths[i]);
            upper[i] = widths[i];
            rhs[i] = ((dedupedPoints[next] - dedupedPoints[i]) * (1 / widths[i]) -
                (dedupedPoints[i] - dedupedPoints[prev]) * (1 / widths[prev])) * 6;
        }
        var alpha = lower[0];
        var beta = upper[n - 1];
        var gamma = -diagonal[0];
        var diagMod = (double[])diagonal.Clone();
        diagMod[0] -= gamma;
        diagMod[n - 1] -= alpha * beta / gamma;
        var u = new double[n];
        u[0] = gamma;
        u[n - 1] = beta;
        var y = (CadVector[])rhs.Clone();
        var z = (double[])u.Clone();
        for (var i = 1; i < n; i++)
        {
            owner.CancellationToken.ThrowIfCancellationRequested();
            var ratio = lower[i] / diagMod[i - 1];
            diagMod[i] -= ratio * upper[i - 1];
            y[i] -= y[i - 1] * ratio;
            z[i] -= z[i - 1] * ratio;
            if (!(diagMod[i] > 0) || !double.IsFinite(diagMod[i]))
                throw new CadImportException("Fit-point SPLINE interpolation is singular.");
        }
        var solY = new CadVector[n];
        var solZ = new double[n];
        solY[n - 1] = y[n - 1] * (1 / diagMod[n - 1]);
        solZ[n - 1] = z[n - 1] / diagMod[n - 1];
        for (var i = n - 2; i >= 0; i--)
        {
            solY[i] = (y[i] - solY[i + 1] * upper[i]) * (1 / diagMod[i]);
            solZ[i] = (z[i] - upper[i] * solZ[i + 1]) / diagMod[i];
        }
        var vLast = alpha / gamma;
        var denom = 1.0 + solZ[0] + vLast * solZ[n - 1];
        if (Math.Abs(denom) <= 1e-15 || !double.IsFinite(denom))
            throw new CadImportException("Fit-point SPLINE interpolation is singular.");
        var dotVY = solY[0] + solY[n - 1] * vLast;
        var second = new CadVector[n];
        for (var i = 0; i < n; i++) second[i] = solY[i] - dotVY * (solZ[i] / denom);

        return BuildCubicBezierSpline((source.Flags | SplineFlags.Closed) & ~SplineFlags.Rational, dedupedPoints, n, widths, second, closed: true);
    }

    private Spline BuildCubicBezierSpline(
        SplineFlags flags,
        List<CadVector> points,
        int segmentCount,
        double[] widths,
        CadVector[] second,
        bool closed)
    {
        static XYZ ToXyz(CadVector p) => new(p.X, p.Y, p.Z);
        var result = new Spline { Degree = 3, Flags = flags };
        result.ControlPoints.Add(ToXyz(points[0]));
        result.Knots.AddRange(new double[] { 0, 0, 0, 0 });
        var parameter = 0.0;
        var pointCount = closed ? segmentCount : segmentCount + 1;
        for (var i = 0; i < segmentCount; i++)
        {
            owner.CancellationToken.ThrowIfCancellationRequested();
            var next = (i + 1) % pointCount;
            var h = widths[i];
            var chordDerivative = (points[next] - points[i]) * (1 / h);
            var initialDerivative = chordDerivative - (second[i] * 2 + second[next]) * (h / 6);
            var finalDerivative = chordDerivative + (second[i] + second[next] * 2) * (h / 6);
            result.ControlPoints.Add(ToXyz(points[i] + initialDerivative * (h / 3)));
            result.ControlPoints.Add(ToXyz(points[next] - finalDerivative * (h / 3)));
            result.ControlPoints.Add(ToXyz(points[next]));
            parameter += h;
            if (i < segmentCount - 1) result.Knots.AddRange(new[] { parameter, parameter, parameter });
        }
        result.Knots.AddRange(new double[] { 1, 1, 1, 1 });
        return result;
    }
}
