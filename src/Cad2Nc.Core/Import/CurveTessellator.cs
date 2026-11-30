using ACadSharp.Entities;

namespace Cad2Nc.Core;

/// <summary>
/// Tessellates circles, circular arcs, ellipses, and bulged polylines in post-transform millimetre space.
/// </summary>
internal sealed class CurveTessellator(CadEntityFlattener owner)
{
    public static double PositiveSweep(double start, double end)
    {
        var sweep = (end - start) % Math.Tau;
        return sweep <= 0 ? sweep + Math.Tau : sweep;
    }

    public List<CadVector> CirclePoints(Circle circle, CadTransform transform, double start, double sweep)
    {
        if (!(circle.Radius > 0) || !double.IsFinite(circle.Radius))
            throw new CadImportException("Invalid circle/arc radius.");
        var ocs = transform.Then(CadTransform.Ocs(circle.Normal));
        return ParametricArc(
            ocs.Point(CadVector.From(circle.Center)),
            ocs.Vector(new(circle.Radius, 0, 0)),
            ocs.Vector(new(0, circle.Radius, 0)),
            start,
            sweep);
    }

    public List<CadVector> ParametricArc(CadVector center, CadVector u, CadVector v, double start, double sweep)
    {
        if (!double.IsFinite(start) || !double.IsFinite(sweep))
            throw new CadImportException("Invalid curve parameters.");
        CadVector Evaluate(double angle) => center + u * Math.Cos(angle) + v * Math.Sin(angle);
        // Analytic extrema are checked before any tessellation allocation, including Z extrema.
        var extrema = new List<CadVector> { Evaluate(start), Evaluate(start + sweep) };
        var extremaFractions = new List<double>();
        foreach (var angle in new[] { Math.Atan2(v.X, u.X), Math.Atan2(v.Y, u.Y), Math.Atan2(v.Z, u.Z) })
        foreach (var candidate in new[] { angle, angle + Math.PI })
        {
            var delta = (candidate - start) % Math.Tau;
            if (delta < 0) delta += Math.Tau;
            if (Math.Abs(sweep) >= Math.Tau - 1e-12 || (sweep >= 0 ? delta <= sweep : (delta == 0 || delta - Math.Tau >= sweep)))
            {
                extrema.Add(Evaluate(candidate));
                var distance = sweep >= 0 ? delta : delta == 0 ? 0 : delta - Math.Tau;
                extremaFractions.Add(distance / sweep);
            }
        }
        owner.ValidateBounds(extrema);
        var zExtremaLo = extrema.Min(p => p.Z);
        var zExtremaHi = extrema.Max(p => p.Z);
        if (zExtremaHi - zExtremaLo > owner.ZTolerance)
        {
            if (!owner.Options.TolerantRecovery)
                throw new CadImportException("Non-planar curve cannot be projected to XY.");
            owner.ExpandZRange(zExtremaLo, zExtremaHi);
        }
        var radiusBound = Math.Sqrt(u.Length * u.Length + v.Length * v.Length);
        var step = Math.Min(Math.PI / 2, 2 * Math.Acos(Math.Clamp(1 - owner.CurveTolerance / Math.Max(radiusBound, 1e-300), -1, 1)));
        if (!(step > 0)) CadEntityFlattener.ThrowResourceLimit("Curve requires too many flattened vertices.");
        var required = Math.Ceiling(Math.Abs(sweep) / step);
        if (!double.IsFinite(required) || required + 1 > owner.Options.Limits.MaxEntityVertices)
            CadEntityFlattener.ThrowResourceLimit("Curve exceeds the flattened vertices resource limit.");
        var segments = Math.Max(1, (int)required);
        owner.CheckPendingVertices(segments + 1 + extremaFractions.Count);
        var fullCircle = Math.Abs(Math.Abs(sweep) - Math.Tau) < 1e-12;
        var samples = new List<(double T, int Priority)>(segments + 1 + extremaFractions.Count) { (0.0, 2) };
        for (var i = 1; i < segments; i++)
            samples.Add(((double)i / segments, 0));
        samples.Add((1.0, 2));
        foreach (var fraction in extremaFractions)
            if (fraction > 0 && fraction < 1) samples.Add((fraction, 1));
        samples.Sort((a, b) =>
        {
            var cmp = a.T.CompareTo(b.T);
            return cmp != 0 ? cmp : b.Priority.CompareTo(a.Priority);
        });
        // Prevent extremum insertion from creating sub-0.001 mm micro-segments
        // next to uniform samples while preserving exact endpoints and extrema.
        var minSpacing = Math.Min(0.002, radiusBound * 0.25);
        var minSpacingSq = minSpacing * minSpacing;
        var kept = new List<(CadVector Point, int Priority)>(samples.Count);
        foreach (var sample in samples)
        {
            owner.CancellationToken.ThrowIfCancellationRequested();
            var point = sample.T == 1.0 && fullCircle && kept.Count > 0
                ? kept[0].Point
                : Evaluate(start + sweep * sample.T);
            if (kept.Count == 0)
            {
                kept.Add((point, sample.Priority));
                continue;
            }
            var previous = kept[^1];
            if (sample.Priority < 2 && GeometryMath.DistanceSquared(previous.Point.X, previous.Point.Y, point.X, point.Y) < minSpacingSq)
            {
                if (sample.Priority > previous.Priority)
                    kept[^1] = (point, sample.Priority);
                continue;
            }
            kept.Add((point, sample.Priority));
        }
        while (kept.Count > (fullCircle ? 4 : 2) &&
               kept[^2].Priority < 2 &&
               GeometryMath.DistanceSquared(kept[^2].Point.X, kept[^2].Point.Y, kept[^1].Point.X, kept[^1].Point.Y) < minSpacingSq)
        {
            kept.RemoveAt(kept.Count - 2);
        }
        var result = new List<CadVector>(kept.Count);
        for (var i = 0; i < kept.Count; i++) result.Add(kept[i].Point);
        if (fullCircle && result.Count > 1) result[^1] = result[0];
        return result;
    }

    public List<CadVector> PolylinePoints(
        (CadVector Point, double Bulge)[] vertices,
        bool closed,
        CadTransform transform,
        string type,
        ref bool recordedDegenerate)
    {
        if (vertices.Length == 0) return [];
        if (vertices.Length == 1)
        {
            var single = transform.Point(vertices[0].Point);
            owner.ValidateBounds([single]);
            return [single];
        }
        owner.ValidateBounds(vertices.Select(v => transform.Point(v.Point)));
        var result = new List<CadVector> { transform.Point(vertices[0].Point) };
        var segmentCount = closed ? vertices.Length : vertices.Length - 1;
        for (var i = 0; i < segmentCount; i++)
        {
            var (a, bulge) = vertices[i];
            var b = vertices[(i + 1) % vertices.Length].Point;
            if (!double.IsFinite(bulge)) throw new CadImportException("Invalid POLYLINE bulge.");
            if (Math.Abs(bulge) < 1e-15) result.Add(transform.Point(b));
            else
            {
                var chord = b - a;
                var length = Math.Sqrt(chord.X * chord.X + chord.Y * chord.Y);
                if (length <= 1e-12)
                {
                    owner.RecordDegenerateSkipped(type);
                    recordedDegenerate = true;
                    result.Add(transform.Point(b));
                    continue;
                }
                var center = (a + b) * .5 + new CadVector(-chord.Y, chord.X, 0) * ((1 - bulge * bulge) / (4 * bulge));
                var radius = length * (1 + bulge * bulge) / (4 * Math.Abs(bulge));
                var start = Math.Atan2(a.Y - center.Y, a.X - center.X);
                var arc = ParametricArc(
                    transform.Point(center),
                    transform.Vector(new(radius, 0, 0)),
                    transform.Vector(new(0, radius, 0)),
                    start,
                    4 * Math.Atan(bulge));
                owner.CheckPendingVertices(result.Count + arc.Count - 1);
                result.AddRange(arc.Skip(1));
                result[^1] = transform.Point(b);
            }
            owner.CheckPendingVertices(result.Count);
        }
        return result;
    }
}
