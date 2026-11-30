using System.Collections.Immutable;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Operation.Buffer;

namespace Cad2Nc.Core;

internal sealed record PlanningSource(Contour Contour, Polygon Geometry, ContourSelection Selection, bool IsSheet)
{
    public string Id => Contour.Id;
    public bool Inside => Selection.Side == CutSide.Inside;
    // An explicitly trusted SheetContourId is a motherboard even when an
    // importer did not mark that contour as an outer candidate.
    public bool OuterCandidate => Contour.IsOuterCandidate || IsSheet;
}

internal sealed record PlanningProfile(PlanningSource Source, Polygon Geometry);

/// <summary>
/// Computes finished profiles, cutter-centre offset rings, narrow-feature checks, and micro-segment cleanup.
/// </summary>
internal static class OffsetCalculator
{
    private static readonly GeometryFactory Factory = new();

    public static Geometry FinishedEdge(Polygon source, double allowance, bool inside) =>
        Offset(source, inside ? allowance : -allowance);

    public static Geometry Offset(Polygon polygon, double distance)
    {
        Geometry geometry = Math.Abs(distance) <= GeometryTolerances.OffsetZeroEpsilon
            ? polygon
            : BufferOp.Buffer(polygon, distance, new BufferParameters
            {
                QuadrantSegments = 12,
                JoinStyle = JoinStyle.Round,
                // Preserve short source features before forming the buffer.
                SimplifyFactor = 0,
            });
        return geometry.IsValid ? geometry : GeometryFixer.Fix(geometry);
    }

    public static (List<PlanningProfile> Profiles, List<Toolpath> RawPaths, List<Diagnostic> Failures)
        ComputeRawToolpaths(PlanningSource[] selected, ConversionConfig config, CancellationToken cancellationToken)
    {
        var profiles = new List<PlanningProfile>(selected.Length);
        var rawPaths = new List<Toolpath>(selected.Length);
        var failures = new List<Diagnostic>();
        foreach (var source in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finished = GeometryMath.CollectPolygons(Offset(source.Geometry,
                source.Inside ? config.Machining.EdgeAllowance : -config.Machining.EdgeAllowance));
            if (finished.Count != 1 || finished[0].NumInteriorRings != 0)
            {
                failures.Add(ToolpathPlanner.Failure("plan.finished_profile",
                    $"{source.Id} 的成品边在 {config.Machining.EdgeAllowance:g} mm 留量下坍塌、分裂或封闭凹槽",
                    "EdgeAllowance",
                    "请切换到高级模式减小单边留量（或设为 0 mm），或检查该轮廓的窄小尺寸。",
                    source.Id));
                continue;
            }
            var centre = GeometryMath.CollectPolygons(Offset(finished[0], source.Inside ? -config.Tool.Radius : config.Tool.Radius));
            if (centre.Count != 1 || centre[0].NumInteriorRings != 0)
            {
                failures.Add(ToolpathPlanner.Failure("plan.tool_fit",
                    $"{source.Id} 的刀心路线在直径 {config.Tool.Diameter:g} mm 刀具下坍塌、分裂或封闭凹槽",
                    "Diameter",
                    "请减小刀具直径（如改用更小直径铣刀）或检查该轮廓的窄槽尺寸。",
                    source.Id));
                continue;
            }
            if (LosesNarrowFeature(finished[0], centre[0], config.Tool.Radius, source.Inside))
            {
                failures.Add(ToolpathPlanner.Failure("plan.tool_fit",
                    $"{source.Id} 存在直径 {config.Tool.Diameter:g} mm 刀具无法进入的窄小特征",
                    "Diameter",
                    "请减小刀具直径（如改用更小直径铣刀）或检查该轮廓的窄槽尺寸。",
                    source.Id));
                continue;
            }
            var ring = CleanMicroSegments(DirectedRing(centre[0], config.Machining.CutDirection == CutDirection.Counterclockwise));
            if (ring.Length < 4)
            {
                failures.Add(ToolpathPlanner.Failure("plan.tool_fit",
                    $"{source.Id} 生成了退化刀路",
                    "Diameter",
                    "请减小刀具直径（如改用更小直径铣刀）或检查该轮廓的窄槽尺寸。",
                    source.Id));
                continue;
            }
            profiles.Add(new(source, finished[0]));
            rawPaths.Add(new(source.Id, source.Contour.Layer,
                ring.Select(c => new Point2(c.X, c.Y)).ToImmutableArray(),
                source.Inside ? -config.NetToolOffset : config.NetToolOffset, config.Machining.CutDirection));
        }
        return (profiles, rawPaths, failures);
    }

    private static bool LosesNarrowFeature(Polygon finished, Polygon centre, double radius, bool inside)
    {
        var reconstructed = GeometryMath.CollectPolygons(Offset(centre, inside ? radius : -radius));
        if (reconstructed.Count != 1) return true;
        var difference = inside
            ? finished.Difference(reconstructed[0])
            : reconstructed[0].Difference(finished);
        var areaTolerance = Math.Max(1e-6, radius * radius * 2e-4);
        foreach (var component in GeometryMath.CollectPolygons(difference))
        {
            if (component.Area <= areaTolerance) continue;
            // Sub-resolution slivers can connect separate corner remnants.
            // Measure the surviving regions individually after removing those connections.
            var significantRegions = BufferOp.Buffer(component, -GeometryTolerances.HalfAxisResolution, new BufferParameters(16));
            foreach (var region in GeometryMath.CollectPolygons(significantRegions))
            {
                var bounds = region.EnvelopeInternal;
                if (region.Area > radius * radius * 0.25 ||
                    Math.Max(bounds.Width, bounds.Height) > radius * 2 + GeometryTolerances.AxisResolution)
                    return true;
            }
        }
        return false;
    }

    private static Coordinate[] DirectedRing(Polygon polygon, bool counterClockwise)
    {
        var coordinates = polygon.ExteriorRing.Coordinates;
        if (coordinates.Length < 4) return coordinates;
        var open = coordinates[..^1];
        if (Orientation.IsCCW(coordinates) != counterClockwise) Array.Reverse(open);
        var start = 0;
        for (var i = 1; i < open.Length; i++)
            if (open[i].X < open[start].X || open[i].X == open[start].X && open[i].Y < open[start].Y)
                start = i;
        var result = new Coordinate[open.Length + 1];
        for (var i = 0; i < open.Length; i++) result[i] = open[(start + i) % open.Length].Copy();
        result[^1] = result[0].Copy();
        return result;
    }

    private static Coordinate[] CleanMicroSegments(Coordinate[] closedRing)
    {
        if (closedRing.Length < 4) return closedRing;
        // Any segment with max(|dx|, |dy|) <= AxisResolution can collapse to a
        // zero-length move on the 0.001 mm NC grid depending on origin translation.
        const double threshold = GeometryTolerances.MicroSegmentThreshold;
        static bool IsMicro(Coordinate a, Coordinate b) =>
            Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)) <= threshold;

        var openCount = closedRing.Length - 1;
        var kept = new List<Coordinate>(openCount + 1) { closedRing[0] };
        var dropped = false;
        for (var i = 1; i < openCount; i++)
        {
            if (IsMicro(kept[^1], closedRing[i]))
            {
                dropped = true;
                continue;
            }
            kept.Add(closedRing[i]);
        }
        while (kept.Count > 3 && IsMicro(kept[^1], kept[0]))
        {
            kept.RemoveAt(kept.Count - 1);
            dropped = true;
        }
        if (!dropped || kept.Count < 3) return closedRing;
        kept.Add(kept[0].Copy());
        try
        {
            var candidate = Factory.CreatePolygon(Factory.CreateLinearRing(kept.ToArray()));
            if (candidate.IsEmpty || candidate.Area <= 0 || !candidate.IsValid)
                return closedRing;
        }
        catch (ArgumentException) { return closedRing; }
        catch (TopologyException) { return closedRing; }
        return kept.ToArray();
    }
}
