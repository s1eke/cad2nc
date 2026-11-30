using System.Collections.Immutable;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

/// <summary>
/// Validates nesting relationships, tool clearances between parts/holes/unselected siblings,
/// and inner hole containment inside host parts.
/// </summary>
internal static class ClearanceValidator
{
    public static void AddNestedOutsideWarnings(
        STRtree<PlanningSource> sourceTree,
        PlanningSource[] selected,
        ImmutableArray<Diagnostic>.Builder diagnostics,
        CancellationToken cancellationToken)
    {
        var selectedIds = selected.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var source in selected.Where(s => !s.Inside))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var container = ClosestContainer(sourceTree, source);
            if (container is not null && !container.Inside && !selectedIds.Contains(container.Id) && !container.OuterCandidate)
                diagnostics.Add(new("nested_outside", $"轮廓 {source.Id} 位于未选中的 {container.Id} 内；请确认它是独立零件，而不是内孔。",
                    DiagnosticSeverity.Warning, source.Id, RequiresConfirmation: true, RelatedField: "CutSide", RelatedContourIds: [source.Id, container.Id]));
        }
    }

    public static List<Diagnostic> OutsideClearanceFailures(
        PlanningSource[] sources,
        STRtree<PlanningSource> sourceTree,
        List<PlanningProfile> profiles,
        double diameter,
        CancellationToken cancellationToken)
    {
        var outside = profiles.Where(p => !p.Source.Inside).ToArray();
        var inside = profiles.Where(p => p.Source.Inside).ToArray();
        var failures = new List<Diagnostic>();
        var tolerance = Math.Max(1e-7, diameter * 1e-9);
        var selectedIds = outside.Select(p => p.Source.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var profile in outside)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var container = ClosestContainer(sourceTree, profile.Source);
            if (container is not null && !container.Inside && selectedIds.Contains(container.Id) && !container.OuterCandidate)
                failures.Add(ToolpathPlanner.Failure("plan.outside_clearance",
                    $"{profile.Source.Id} 嵌套在非母板外轮廓 {container.Id} 中；如果它是孔，请设为内侧加工",
                    "CutSide",
                    "请切换到高级模式将内部轮廓设为“内侧加工”，或取消勾选外层母板轮廓。",
                    profile.Source.Id, container.Id));
        }
        var tree = new STRtree<int>();
        for (var i = 0; i < outside.Length; i++) tree.Insert(outside[i].Geometry.EnvelopeInternal, i);
        tree.Build();
        for (var i = 0; i < outside.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = outside[i];
            foreach (var otherIndex in tree.Query(GeometryMath.ExpandedEnvelope(first.Geometry, diameter + tolerance)))
            {
                if (otherIndex <= i) continue;
                var second = outside[otherIndex];
                var clearance = first.Geometry.Boundary.Distance(second.Geometry.Boundary);
                if (clearance + tolerance < diameter)
                    failures.Add(ToolpathPlanner.Failure("plan.outside_clearance",
                        $"{first.Source.Id}/{second.Source.Id} 的成品边间隙仅 {clearance:F3} mm",
                        "Diameter",
                        "请减小刀具直径，或增大相邻零件之间的排料间距。",
                        first.Source.Id, second.Source.Id));
            }
        }
        if (inside.Length != 0)
        {
            var insideTree = new STRtree<int>();
            for (var i = 0; i < inside.Length; i++) insideTree.Insert(inside[i].Geometry.EnvelopeInternal, i);
            insideTree.Build();
            foreach (var profile in outside)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var insideIndex in insideTree.Query(GeometryMath.ExpandedEnvelope(profile.Geometry, diameter + tolerance)))
                {
                    var hole = inside[insideIndex];
                    // A hole contained inside this outside part is validated by InsideRelationshipFailures.
                    if (profile.Source.Geometry.Covers(hole.Source.Geometry)) continue;
                    var clearance = profile.Geometry.Boundary.Distance(hole.Geometry.Boundary);
                    if (clearance + tolerance < diameter)
                        failures.Add(ToolpathPlanner.Failure("plan.outside_clearance",
                            $"{profile.Source.Id}/{hole.Source.Id} 的成品边间隙仅 {clearance:F3} mm",
                            "Diameter",
                            "请减小刀具直径，或增大相邻零件之间的排料间距。",
                            profile.Source.Id, hole.Source.Id));
                }
            }
        }
        // A deselected sibling is protected material, not expendable scrap.
        var unselected = sources.Where(s => !s.Inside && !selectedIds.Contains(s.Id)).ToArray();
        var unselectedTree = new STRtree<PlanningSource>();
        foreach (var source in unselected) unselectedTree.Insert(source.Geometry.EnvelopeInternal, source);
        unselectedTree.Build();
        foreach (var profile in outside)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var other in unselectedTree.Query(GeometryMath.ExpandedEnvelope(profile.Geometry, diameter + tolerance)))
            {
                if (other.Geometry.Covers(profile.Source.Geometry) || profile.Source.Geometry.Covers(other.Geometry)) continue;
                var clearance = profile.Geometry.Boundary.Distance(other.Geometry);
                if (clearance + tolerance < diameter)
                    failures.Add(ToolpathPlanner.Failure("plan.outside_clearance",
                        $"{profile.Source.Id}/未选轮廓 {other.Id} 的间隙仅 {clearance:F3} mm",
                        "Diameter",
                        "请减小刀具直径，或增大相邻零件之间的排料间距。",
                        profile.Source.Id, other.Id));
            }
        }
        return failures;
    }

    public static List<Diagnostic> InsideRelationshipFailures(
        STRtree<PlanningSource> sourceTree,
        List<PlanningProfile> profiles,
        ConversionConfig config,
        CancellationToken cancellationToken)
    {
        var inside = profiles.Where(p => p.Source.Inside).ToArray();
        var outsideFinishedById = profiles.Where(p => !p.Source.Inside)
            .ToDictionary(p => p.Source.Id, p => p.Geometry, StringComparer.Ordinal);
        var failures = new List<Diagnostic>();
        var tolerance = Math.Max(1e-7, config.Tool.Diameter * 1e-9);
        var tree = new STRtree<int>();
        for (var i = 0; i < inside.Length; i++) tree.Insert(inside[i].Geometry.EnvelopeInternal, i);
        tree.Build();
        for (var i = 0; i < inside.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = inside[i];
            foreach (var otherIndex in tree.Query(GeometryMath.ExpandedEnvelope(first.Geometry, tolerance)))
            {
                if (otherIndex <= i) continue;
                var second = inside[otherIndex];
                if (first.Geometry.Intersects(second.Geometry) || first.Geometry.Distance(second.Geometry) <= tolerance)
                    failures.Add(ToolpathPlanner.Failure("plan.inside_relationship",
                        $"孔 {first.Source.Id}/{second.Source.Id} 的成品边相接或重叠",
                        "CutSide",
                        "请切换到高级模式检查内孔加工侧设置或减小单边留量，确保相邻内孔不重叠。",
                        first.Source.Id, second.Source.Id));
            }
            var host = ClosestHost(sourceTree, first.Source, covers: true);
            if (host is null)
            {
                failures.Add(ToolpathPlanner.Failure("plan.inside_relationship",
                    $"孔 {first.Source.Id} 没有包含它的外轮廓",
                    "CutSide",
                    "请切换到高级模式将该轮廓的加工侧改为“外侧加工”，或确认图纸包含其外框轮廓。",
                    first.Source.Id));
                continue;
            }
            Polygon? hostBoundary;
            if (!host.Selection.Included && host.OuterCandidate)
            {
                // An unselected stock sheet is not trimmed by -EdgeAllowance.
                hostBoundary = host.Geometry;
            }
            else if (outsideFinishedById.TryGetValue(host.Id, out var precomputed))
            {
                hostBoundary = precomputed;
            }
            else
            {
                var hostFinished = GeometryMath.CollectPolygons(OffsetCalculator.Offset(host.Geometry, -config.Machining.EdgeAllowance));
                hostBoundary = hostFinished.Count == 1 ? hostFinished[0] : null;
            }
            if (hostBoundary is null || !hostBoundary.Contains(first.Geometry))
                failures.Add(ToolpathPlanner.Failure("plan.inside_relationship",
                    $"孔 {first.Source.Id} 穿透了外轮廓 {host.Id} 的成品边",
                    "EdgeAllowance",
                    "请切换到高级模式减小单边留量，或检查内孔与外轮廓的边距。",
                    first.Source.Id, host.Id));
        }
        return failures;
    }

    private static PlanningSource? ClosestHost(STRtree<PlanningSource> sourceTree, PlanningSource child, bool covers) => sourceTree
        .Query(child.Geometry.EnvelopeInternal)
        .Where(s => s.Id != child.Id && !s.Inside && (covers ? s.Geometry.Covers(child.Geometry) : s.Geometry.Contains(child.Geometry)))
        .OrderBy(s => s.Contour.Area).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>
    /// Returns the immediate enclosing container of <paramref name="child"/>,
    /// including selected Inside cutouts so islands inside cutouts are recognized
    /// as free of the outer part's solid material.
    /// </summary>
    private static PlanningSource? ClosestContainer(STRtree<PlanningSource> sourceTree, PlanningSource child) => sourceTree
        .Query(child.Geometry.EnvelopeInternal)
        .Where(s => s.Id != child.Id && (!s.Inside || s.Selection.Included) && s.Geometry.Contains(child.Geometry))
        .OrderBy(s => s.Contour.Area).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();
}
