using System.Collections.Immutable;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Buffer;

namespace Cad2Nc.Core;

/// <summary>Plans explicitly classified contours as pre-compensated cutter-centre routes.</summary>
public static class ToolpathPlanner
{
    public const int MaxSelectedContours = 2_000;
    private const double AxisResolution = RouteGeometryHelper.AxisResolution;
    private static readonly GeometryFactory Factory = new();

    private sealed record Source(Contour Contour, Polygon Geometry, ContourSelection Selection, bool IsSheet)
    {
        public string Id => Contour.Id;
        public bool Inside => Selection.Side == CutSide.Inside;
        // An explicitly trusted SheetContourId is a motherboard even when an
        // importer did not mark that contour as an outer candidate.  Keep this
        // classification consistent for ordering and nesting/clearance checks.
        public bool OuterCandidate => Contour.IsOuterCandidate || IsSheet;
    }
    private sealed record Profile(Source Source, Polygon Geometry);
    private sealed record StableSheet(string Id, Polygon Geometry);
    private sealed record ReferenceBoundary(int ProfileIndex, Geometry Boundary);
    private readonly record struct EntryChoice(Point2 Point, Point2 QuantizedPoint, bool IsVertex,
        int SegmentIndex, double QuantizedScore);

    public static ToolpathPlan Generate(PlanningRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Document);
        ArgumentNullException.ThrowIfNull(request.Config);
        ArgumentNullException.ThrowIfNull(request.Selection);
        request.Config.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var fixedOrigin = ResolveFixedOrigin(request);
        var sheetId = request.Config.OriginMode == OriginMode.SheetLowerLeft
            ? ResolveSheetContour(request.Document, request.Workpiece).Id : null;
        // An explicit stock contour is meaningful for stability scoring even
        // when the coordinate origin is manual or follows the toolpath. Only
        // treat it as stock when it is a trusted rectangular contour; a stale
        // or non-rectangular id remains an ordinary contour and is reported by
        // ResolveStableSheet below.
        var configuredSheetId = request.Workpiece?.SheetContourId;
        var knownIds = request.Document.Contours.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (knownIds.Count != request.Document.Contours.Length)
            throw new ToolpathGenerationException("轮廓编号重复，不能生成刀路。");
        var unknown = request.Selection.Keys.Where(id => !knownIds.Contains(id)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length != 0)
            throw new ToolpathGenerationException($"轮廓不存在，未生成部分 NC：{string.Join(", ", unknown)}");
        var sources = request.Document.Contours.Select(contour =>
        {
            var isSheet = contour.Id == sheetId ||
                (sheetId is null && contour.Id == configuredSheetId && IsSheetRectangle(contour));
            var selection = request.Selection.GetValueOrDefault(contour.Id) ?? new ContourSelection(!contour.IsOuterCandidate && !isSheet, contour.DefaultCutSide);
            if (!Enum.IsDefined(selection.Side))
                throw new ToolpathGenerationException($"轮廓 {contour.Id} 的加工侧无效。");
            return new Source(contour, contour.Geometry, selection, isSheet);
        }).ToArray();
        var diagnostics = request.Document.Diagnostics.ToBuilder();
        var selectedCandidates = sources.Where(s => s.Selection.Included).ToArray();
        if (selectedCandidates.Length > MaxSelectedContours)
            throw new ToolpathGenerationException($"选择了 {selectedCandidates.Length} 个轮廓，最多允许 {MaxSelectedContours} 个，未生成 NC。");
        StableSheet? stableSheet = null;
        if (selectedCandidates.Length != 0 && request.Config.Machining.PrioritizePartStability)
            stableSheet = ResolveStableSheet(request, diagnostics);
        var selected = request.Config.Machining.PrioritizePartStability
            ? selectedCandidates
                .OrderBy(s => StabilityRank(s, stableSheet))
                .ThenBy(s => s.Contour.Area)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToArray()
            : selectedCandidates
                .OrderBy(s => s.Inside ? 0 : 1)
                .ThenBy(s => s.Contour.Area)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToArray();
        if (selected.Length == 0)
        {
            diagnostics.Add(new("no_selection", "没有选择加工轮廓，未生成刀路。"));
            return MakePlan(request, [], [], fixedOrigin ?? default, diagnostics.ToImmutable());
        }
        diagnostics.Add(request.Config.Machining.PrioritizePartStability
            ? new("plan.workholding_unmodeled",
                "稳定加工顺序可降低零件提前切断后的移动风险，但软件未建模压板、真空、夹具、桥位或底部薄皮，仍需确认可靠装夹。",
                DiagnosticSeverity.Warning, RequiresConfirmation: false)
            : new("plan.stable_order_disabled",
                "当前使用传统逐轮廓加工顺序，零件可能较早完全切断；请确认装夹能够防止移动。",
                DiagnosticSeverity.Warning, RequiresConfirmation: false));

        try
        {
            var sourceTree = new STRtree<Source>();
            foreach (var source in sources) sourceTree.Insert(source.Geometry.EnvelopeInternal, source);
            sourceTree.Build();

            var selectedIds = selected.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var source in selected.Where(s => !s.Inside))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var container = ClosestContainer(sourceTree, source);
                if (container is not null && !container.Inside && !selectedIds.Contains(container.Id) && !container.OuterCandidate)
                    diagnostics.Add(new("nested_outside", $"轮廓 {source.Id} 位于未选中的 {container.Id} 内；请确认它是独立零件，而不是内孔。",
                        DiagnosticSeverity.Warning, source.Id, RequiresConfirmation: true, RelatedField: "CutSide", RelatedContourIds: [source.Id, container.Id]));
            }

            var config = request.Config;
            var profiles = new List<Profile>();
            var rawPaths = new List<Toolpath>();
            var failures = new List<Diagnostic>();
            foreach (var source in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var finished = Polygons(Offset(source.Geometry,
                    source.Inside ? config.Machining.EdgeAllowance : -config.Machining.EdgeAllowance));
                if (finished.Count != 1 || finished[0].NumInteriorRings != 0)
                {
                    failures.Add(Failure("plan.finished_profile", $"{source.Id} 的成品边在 {config.Machining.EdgeAllowance:g} mm 留量下坍塌、分裂或封闭凹槽", "EdgeAllowance",
                        "请切换到高级模式减小单边留量（或设为 0 mm），或检查该轮廓的窄小尺寸。", source.Id));
                    continue;
                }
                var centre = Polygons(Offset(finished[0], source.Inside ? -config.Tool.Radius : config.Tool.Radius));
                if (centre.Count != 1 || centre[0].NumInteriorRings != 0)
                {
                    failures.Add(Failure("plan.tool_fit", $"{source.Id} 的刀心路线在直径 {config.Tool.Diameter:g} mm 刀具下坍塌、分裂或封闭凹槽", "Diameter",
                        "请减小刀具直径（如改用更小直径铣刀）或检查该轮廓的窄槽尺寸。", source.Id));
                    continue;
                }
                if (LosesNarrowFeature(finished[0], centre[0], config.Tool.Radius, source.Inside))
                {
                    failures.Add(Failure("plan.tool_fit", $"{source.Id} 存在直径 {config.Tool.Diameter:g} mm 刀具无法进入的窄小特征", "Diameter",
                        "请减小刀具直径（如改用更小直径铣刀）或检查该轮廓的窄槽尺寸。", source.Id));
                    continue;
                }
                var ring = CleanMicroSegments(DirectedRing(centre[0], config.Machining.CutDirection == CutDirection.Counterclockwise));
                if (ring.Length < 4)
                {
                    failures.Add(Failure("plan.tool_fit", $"{source.Id} 生成了退化刀路", "Diameter",
                        "请减小刀具直径（如改用更小直径铣刀）或检查该轮廓的窄槽尺寸。", source.Id));
                    continue;
                }
                profiles.Add(new(source, finished[0]));
                rawPaths.Add(new(source.Id, source.Contour.Layer,
                    ring.Select(c => new Point2(c.X, c.Y)).ToImmutableArray(),
                    source.Inside ? -config.NetToolOffset : config.NetToolOffset, config.Machining.CutDirection));
            }
            if (failures.Count != 0)
                throw new ToolpathGenerationException($"部分选中轮廓无法加工，未生成部分 NC：{string.Join("；", failures.Select(d => d.Message))}。", failures);
            failures = OutsideClearanceFailures(sources, sourceTree, profiles, config.Tool.Diameter, cancellationToken);
            if (failures.Count != 0)
                throw new ToolpathGenerationException($"外轮廓的加工侧或刀具间隙不满足要求，未生成部分 NC：{string.Join("；", failures.Select(d => d.Message))}。", failures);
            failures = InsideRelationshipFailures(sourceTree, profiles, config, cancellationToken);
            if (failures.Count != 0)
                throw new ToolpathGenerationException($"内孔未被安全包含，未生成部分 NC：{string.Join("；", failures.Select(d => d.Message))}。", failures);
            if (rawPaths.Count == 0) throw new ToolpathGenerationException("选中的轮廓均未产生可加工刀路。");

            var origin = fixedOrigin ?? new Point2(rawPaths.Min(p => p.Points.Min(c => c.X)), rawPaths.Min(p => p.Points.Min(c => c.Y)));
            if (config.Machining.PrioritizePartStability)
                rawPaths = ChooseStableEntries(rawPaths, profiles, stableSheet, origin, config, diagnostics,
                    cancellationToken);
            var normalized = rawPaths.Select(path => path with
            {
                Points = path.Points.Select(p => new Point2(CleanZero(p.X - origin.X), CleanZero(p.Y - origin.Y))).ToImmutableArray(),
            }).ToImmutableArray();
            var finishedProfiles = profiles.Select(p => new FinishedProfile(p.Source.Id,
                p.Geometry.ExteriorRing.Coordinates.Select(c => new Point2(c.X, c.Y)).ToImmutableArray())).ToImmutableArray();
            cancellationToken.ThrowIfCancellationRequested();
            return MakePlan(request, normalized, finishedProfiles, origin, diagnostics.ToImmutable());
        }
        catch (Exception error) when (error is not ToolpathGenerationException and not OperationCanceledException)
        {
            throw new ToolpathGenerationException($"几何计算未能完整完成，未生成部分 NC：{error.Message}");
        }
    }

    /// <summary>Only importer-designated, axis-aligned rectangular stock is selected automatically.</summary>
    public static IReadOnlyList<Contour> FindSheetCandidates(CadDocument document) => document.Contours
        .Where(c => c.IsOuterCandidate && IsSheetRectangle(c)).OrderBy(c => c.Id, StringComparer.Ordinal).ToArray();

    public static Contour ResolveSheetContour(CadDocument document, WorkpieceSetup? workpiece = null)
    {
        if (!string.IsNullOrWhiteSpace(workpiece?.SheetContourId))
        {
            var contour = document.Contours.FirstOrDefault(c => c.Id == workpiece.SheetContourId);
            if (contour is not null && IsSheetRectangle(contour)) return contour;
            throw new ToolpathGenerationException("指定母板不存在或不是轴向矩形，请重新指定母板或手动原点。",
                [Failure("plan.sheet_origin", "指定母板不存在或不是轴向矩形", "SheetContourId",
                    "请切换到高级模式指定母板轮廓，或将原点模式改为“刀路左下角 / 手动原点”。")]);
        }
        var candidates = FindSheetCandidates(document);
        if (candidates.Count == 1) return candidates[0];
        throw new ToolpathGenerationException(candidates.Count == 0
            ? "未找到明确的轴向矩形母板，请指定母板或手动原点。"
            : "存在多个母板候选，请指定母板或手动原点。",
            [Failure("plan.sheet_origin", "请指定唯一母板或手动原点", "SheetContourId",
                "请切换到高级模式指定母板轮廓，或将原点模式改为“刀路左下角 / 手动原点”。")]);
    }

    /// <summary>Returns a stable CAD-space origin, or null for the legacy route minimum.</summary>
    public static Point2? ResolveFixedOrigin(PlanningRequest request)
    {
        if (request.Config.OriginMode == OriginMode.ToolpathMinimum) return null;
        if (request.Config.OriginMode == OriginMode.SheetLowerLeft)
        {
            var sheet = ResolveSheetContour(request.Document, request.Workpiece);
            return new(sheet.Bounds.MinX, sheet.Bounds.MinY);
        }
        if (request.Config.OriginMode == OriginMode.Manual && request.Workpiece?.ManualOrigin is { } point &&
            double.IsFinite(point.X) && double.IsFinite(point.Y)) return point;
        throw new ToolpathGenerationException("请填写有效的 CAD 手动原点 X/Y。",
            [Failure("plan.manual_origin", "请填写有限的手动原点坐标", "ManualOrigin",
                "请切换到高级模式填写有效的手动原点 X/Y 坐标，或将原点模式改为“刀路左下角 / 母板左下角”。")]);
    }

    public static bool IsSheetRectangle(Contour contour)
    {
        var polygon = contour.Geometry;
        var bounds = contour.Bounds;
        if (polygon.NumInteriorRings != 0 || bounds.Width <= 0 || bounds.Height <= 0) return false;
        // Every edge must lie on an envelope side, rather than merely being orthogonal:
        // an almost-rectangular notched polygon is not a trustworthy stock reference.
        // 1e-4 mm (0.1 micron) tolerates large-coordinate floating-point noise while
        // still strictly rejecting real notches and non-rectangular boundaries.
        const double tolerance = 1e-4;
        bool On(double coordinate, double boundary) => Math.Abs(coordinate - boundary) <= tolerance;
        return contour.Points.Zip(contour.Points.Skip(1), (a, b) =>
            On(a.X, bounds.MinX) && On(b.X, bounds.MinX) ||
            On(a.X, bounds.MaxX) && On(b.X, bounds.MaxX) ||
            On(a.Y, bounds.MinY) && On(b.Y, bounds.MinY) ||
            On(a.Y, bounds.MaxY) && On(b.Y, bounds.MaxY)).All(onBoundary => onBoundary);
    }

    private static Source? ClosestHost(STRtree<Source> sourceTree, Source child, bool covers) => sourceTree
        .Query(child.Geometry.EnvelopeInternal)
        .Where(s => s.Id != child.Id && !s.Inside && (covers ? s.Geometry.Covers(child.Geometry) : s.Geometry.Contains(child.Geometry)))
        .OrderBy(s => s.Contour.Area).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>
    /// Returns the immediate enclosing container of <paramref name="child"/>,
    /// including selected Inside cutouts so islands inside cutouts are recognized
    /// as free of the outer part's solid material.
    /// </summary>
    private static Source? ClosestContainer(STRtree<Source> sourceTree, Source child) => sourceTree
        .Query(child.Geometry.EnvelopeInternal)
        .Where(s => s.Id != child.Id && (!s.Inside || s.Selection.Included) && s.Geometry.Contains(child.Geometry))
        .OrderBy(s => s.Contour.Area).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();

    private static List<Diagnostic> OutsideClearanceFailures(Source[] sources, STRtree<Source> sourceTree,
        List<Profile> profiles, double diameter, CancellationToken cancellationToken)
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
                failures.Add(Failure("plan.outside_clearance", $"{profile.Source.Id} 嵌套在非母板外轮廓 {container.Id} 中；如果它是孔，请设为内侧加工", "CutSide",
                    "请切换到高级模式将内部轮廓设为“内侧加工”，或取消勾选外层母板轮廓。", profile.Source.Id, container.Id));
        }
        var tree = new STRtree<int>();
        for (var i = 0; i < outside.Length; i++) tree.Insert(outside[i].Geometry.EnvelopeInternal, i);
        tree.Build();
        for (var i = 0; i < outside.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = outside[i];
            foreach (var otherIndex in tree.Query(ExpandedEnvelope(first.Geometry, diameter + tolerance)))
            {
                if (otherIndex <= i) continue;
                var second = outside[otherIndex];
                var clearance = first.Geometry.Boundary.Distance(second.Geometry.Boundary);
                if (clearance + tolerance < diameter)
                    failures.Add(Failure("plan.outside_clearance", $"{first.Source.Id}/{second.Source.Id} 的成品边间隙仅 {clearance:F3} mm", "Diameter",
                        "请减小刀具直径，或增大相邻零件之间的排料间距。", first.Source.Id, second.Source.Id));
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
                foreach (var insideIndex in insideTree.Query(ExpandedEnvelope(profile.Geometry, diameter + tolerance)))
                {
                    var hole = inside[insideIndex];
                    // A hole contained inside this outside part is validated by InsideRelationshipFailures.
                    if (profile.Source.Geometry.Covers(hole.Source.Geometry)) continue;
                    var clearance = profile.Geometry.Boundary.Distance(hole.Geometry.Boundary);
                    if (clearance + tolerance < diameter)
                        failures.Add(Failure("plan.outside_clearance", $"{profile.Source.Id}/{hole.Source.Id} 的成品边间隙仅 {clearance:F3} mm", "Diameter",
                            "请减小刀具直径，或增大相邻零件之间的排料间距。", profile.Source.Id, hole.Source.Id));
                }
            }
        }
        // A deselected sibling is protected material, not expendable scrap.
        var unselected = sources.Where(s => !s.Inside && !selectedIds.Contains(s.Id)).ToArray();
        var unselectedTree = new STRtree<Source>();
        foreach (var source in unselected) unselectedTree.Insert(source.Geometry.EnvelopeInternal, source);
        unselectedTree.Build();
        foreach (var profile in outside)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var other in unselectedTree.Query(ExpandedEnvelope(profile.Geometry, diameter + tolerance)))
            {
                if (other.Geometry.Covers(profile.Source.Geometry) || profile.Source.Geometry.Covers(other.Geometry)) continue;
                var clearance = profile.Geometry.Boundary.Distance(other.Geometry);
                if (clearance + tolerance < diameter)
                    failures.Add(Failure("plan.outside_clearance", $"{profile.Source.Id}/未选轮廓 {other.Id} 的间隙仅 {clearance:F3} mm", "Diameter",
                        "请减小刀具直径，或增大相邻零件之间的排料间距。", profile.Source.Id, other.Id));
            }
        }
        return failures;
    }

    private static List<Diagnostic> InsideRelationshipFailures(STRtree<Source> sourceTree, List<Profile> profiles,
        ConversionConfig config, CancellationToken cancellationToken)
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
            foreach (var otherIndex in tree.Query(ExpandedEnvelope(first.Geometry, tolerance)))
            {
                if (otherIndex <= i) continue;
                var second = inside[otherIndex];
                if (first.Geometry.Intersects(second.Geometry) || first.Geometry.Distance(second.Geometry) <= tolerance)
                    failures.Add(Failure("plan.inside_relationship", $"孔 {first.Source.Id}/{second.Source.Id} 的成品边相接或重叠", "CutSide",
                        "请切换到高级模式检查内孔加工侧设置或减小单边留量，确保相邻内孔不重叠。", first.Source.Id, second.Source.Id));
            }
            var host = ClosestHost(sourceTree, first.Source, covers: true);
            if (host is null)
            {
                failures.Add(Failure("plan.inside_relationship", $"孔 {first.Source.Id} 没有包含它的外轮廓", "CutSide",
                    "请切换到高级模式将该轮廓的加工侧改为“外侧加工”，或确认图纸包含其外框轮廓。", first.Source.Id));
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
                var hostFinished = Polygons(Offset(host.Geometry, -config.Machining.EdgeAllowance));
                hostBoundary = hostFinished.Count == 1 ? hostFinished[0] : null;
            }
            if (hostBoundary is null || !hostBoundary.Contains(first.Geometry))
                failures.Add(Failure("plan.inside_relationship", $"孔 {first.Source.Id} 穿透了外轮廓 {host.Id} 的成品边", "EdgeAllowance",
                    "请切换到高级模式减小单边留量，或检查内孔与外轮廓的边距。", first.Source.Id, host.Id));
        }
        return failures;
    }

    /// <summary>
    /// Resolves a stock contour for stability scoring without making stock
    /// discovery a planning error.  Unlike the sheet-origin path, a missing or
    /// ambiguous stock only means that the sheet-edge part of the score is
    /// unavailable; other selected finished edges remain useful references.
    /// </summary>
    private static StableSheet? ResolveStableSheet(PlanningRequest request,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        var requestedId = request.Workpiece?.SheetContourId;
        if (!string.IsNullOrWhiteSpace(requestedId))
        {
            var explicitContour = request.Document.Contours.FirstOrDefault(c => c.Id == requestedId);
            if (explicitContour is not null && IsSheetRectangle(explicitContour))
                return new(explicitContour.Id, explicitContour.Geometry);

            AddStableSheetDiagnostic(diagnostics,
                "指定母板不存在或不是可信的轴向矩形；安全下刀点仍会参考其他成品边，但无法评估板边距离。",
                requestedId is null ? [] : [requestedId]);
            return null;
        }

        var candidates = FindSheetCandidates(request.Document);
        if (candidates.Count == 1)
            return new(candidates[0].Id, candidates[0].Geometry);

        var message = candidates.Count == 0
            ? "未找到唯一可信的母板边界；安全下刀点仍会参考其他成品边，但无法评估板边距离。"
            : "存在多个母板候选且未指定母板；安全下刀点仍会参考其他成品边，但无法确定板边距离。";
        AddStableSheetDiagnostic(diagnostics, message, candidates.Select(c => c.Id).ToImmutableArray());
        return null;
    }

    private static void AddStableSheetDiagnostic(ImmutableArray<Diagnostic>.Builder diagnostics,
        string message, ImmutableArray<string> contourIds)
    {
        // Importers may already have supplied a same-code warning. Keep one
        // planner diagnostic per generation so the warning is not duplicated.
        if (diagnostics.Any(d => d.Code == "plan.stable_sheet_unknown")) return;
        diagnostics.Add(new("plan.stable_sheet_unknown", message, DiagnosticSeverity.Warning,
            RequiresConfirmation: false, RelatedField: "SheetContourId", RelatedContourIds: contourIds));
    }

    private static int StabilityRank(Source source, StableSheet? sheet) =>
        source.Inside ? 0 : (source.OuterCandidate || sheet?.Id == source.Id ? 2 : 1);

    /// <summary>
    /// Re-rotates each completed route to a point whose worst clearance is as
    /// large as possible.  Rotation (and an optional exact segment midpoint)
    /// leaves the directed contour unchanged; no geometry is re-offset here.
    /// </summary>
    private static List<Toolpath> ChooseStableEntries(IReadOnlyList<Toolpath> paths,
        IReadOnlyList<Profile> profiles, StableSheet? sheet, Point2 origin, ConversionConfig config,
        ImmutableArray<Diagnostic>.Builder diagnostics, CancellationToken cancellationToken)
    {
        var hasOtherReferences = profiles.Count > 1;
        var referenceTree = new STRtree<ReferenceBoundary>();
        var allReferenceBounds = new Envelope();
        if (hasOtherReferences)
        {
            for (var i = 0; i < profiles.Count; i++)
            {
                var boundary = profiles[i].Geometry.Boundary;
                referenceTree.Insert(boundary.EnvelopeInternal, new(i, boundary));
                allReferenceBounds.ExpandToInclude(boundary.EnvelopeInternal);
            }
            referenceTree.Build();
        }
        var sheetBoundary = sheet?.Geometry.Boundary;
        var preparedSheet = sheet is null ? null : PreparedGeometryFactory.Prepare(sheet.Geometry);

        var chosen = new List<Toolpath>(paths.Count);
        for (var pathIndex = 0; pathIndex < paths.Count; pathIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = paths[pathIndex];
            if (!hasOtherReferences && sheet is null)
            {
                AddEntryFallbackDiagnostic(diagnostics, path.ContourId,
                    "没有可评分的安全参考几何，保留原左下角起点。");
                chosen.Add(path);
                continue;
            }

            var best = FindBestEntryCandidate(path, pathIndex, origin, config, hasOtherReferences,
                referenceTree, allReferenceBounds, sheetBoundary, preparedSheet, cancellationToken);
            if (best is not { } winner)
            {
                AddEntryFallbackDiagnostic(diagnostics, path.ContourId,
                    "候选下刀点在 0.001 mm 量化后全部退化，保留原左下角起点。");
                chosen.Add(path);
                continue;
            }
            var route = winner.IsVertex
                ? RotateAtVertex(path.Points, winner.SegmentIndex)
                : RotateAtSegmentMidpoint(path.Points, winner.SegmentIndex, winner.Point);
            chosen.Add(path with { Points = route });
        }
        return chosen;
    }

    private static void AddEntryFallbackDiagnostic(ImmutableArray<Diagnostic>.Builder diagnostics,
        string contourId, string reason)
    {
        diagnostics.Add(new("plan.stable_entry_fallback", $"轮廓 {contourId}{reason}",
            DiagnosticSeverity.Warning, contourId, RequiresConfirmation: false,
            RelatedField: "PrioritizePartStability", RelatedContourIds: [contourId]));
    }

    private static EntryChoice? FindBestEntryCandidate(Toolpath path, int pathIndex, Point2 origin,
        ConversionConfig config, bool hasOtherReferences, STRtree<ReferenceBoundary> referenceTree,
        Envelope allReferenceBounds, Geometry? sheetBoundary, IPreparedGeometry? preparedSheet,
        CancellationToken cancellationToken)
    {
        var points = path.Points;
        if (points.Length < 4 || points[0] != points[^1]) return null;
        var openCount = points.Length - 1;
        // Validate the quantized closed polygon once for all vertex rotations:
        // rotating the starting vertex does not alter quantized vertices, segment
        // lengths, or polygon topology.
        var relativeBase = new Point2[points.Length];
        for (var i = 0; i < points.Length; i++)
            relativeBase[i] = new Point2(points[i].X - origin.X, points[i].Y - origin.Y);
        if (!RouteGeometryHelper.TryQuantizeClosedRoute(relativeBase, out var baseQuantized))
            return null;

        var isRamp = config.Machining.EntryMode == EntryMode.Ramp;
        var rampLength = config.Machining.RampLength;
        EntryChoice? best = null;

        void Consider(EntryChoice candidate)
        {
            if (best is null || IsBetterEntry(candidate, best.Value))
                best = candidate;
        }

        for (var vertexIndex = 0; vertexIndex < openCount; vertexIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Point2? release = null;
            if (isRamp)
            {
                if (!RouteGeometryHelper.TryAdvanceAlongQuantizedRoute(baseQuantized, vertexIndex,
                        rampLength, out var pos, out var hasMovement) || !hasMovement)
                    continue;
                release = ToCadCoordinates(pos.Point, origin);
            }
            var candidate = points[vertexIndex];
            var score = EntryScore(candidate, release, pathIndex, config, hasOtherReferences,
                referenceTree, allReferenceBounds, sheetBoundary, preparedSheet);
            if (!double.IsFinite(score)) continue;
            // Quantize the score before ordering.  This keeps a sub-micron
            // floating-point difference from changing a deterministic
            // vertex/coordinate tie-break, including for negative
            // signed distances outside the stock.
            Consider(new(candidate, RouteGeometryHelper.Quantize(candidate), true, vertexIndex,
                RouteGeometryHelper.Quantize(score)));
        }

        var relativeMidBuffer = new Point2[openCount + 2];
        for (var segmentIndex = 0; segmentIndex < openCount; segmentIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var a = points[segmentIndex];
            var b = points[segmentIndex + 1];
            var midpoint = new Point2((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            var qa = baseQuantized.Points[segmentIndex];
            var qb = baseQuantized.Points[segmentIndex + 1];
            var relMid = new Point2(midpoint.X - origin.X, midpoint.Y - origin.Y);
            var qm = RouteGeometryHelper.Quantize(relMid);
            // A midpoint which lands on an endpoint after NC quantization would
            // create a zero-length move.  Reject it before inserting it into the
            // route; valid midpoints are kept at their exact CAD-space position.
            if (qa == qb || qm == qa || qm == qb) continue;

            var collinear = qa.X == qb.X && qm.X == qa.X ||
                qa.Y == qb.Y && qm.Y == qa.Y ||
                Math.Abs((qm.X - qa.X) * (qb.Y - qa.Y) - (qm.Y - qa.Y) * (qb.X - qa.X)) <= 1e-12;
            RouteGeometryHelper.QuantizedRoute midQuantized = default;
            if (!collinear)
            {
                relativeMidBuffer[0] = relMid;
                for (var offset = 1; offset <= openCount; offset++)
                    relativeMidBuffer[offset] = relativeBase[(segmentIndex + offset) % openCount];
                relativeMidBuffer[openCount + 1] = relMid;
                if (!RouteGeometryHelper.TryQuantizeClosedRoute(relativeMidBuffer, out midQuantized))
                    continue;
            }
            else if (isRamp)
            {
                midQuantized = BuildCollinearMidpointQuantizedRoute(baseQuantized, segmentIndex, qm);
            }

            Point2? release = null;
            if (isRamp)
            {
                if (!RouteGeometryHelper.TryAdvanceAlongQuantizedRoute(midQuantized, 0,
                        rampLength, out var pos, out var hasMovement) || !hasMovement)
                    continue;
                release = ToCadCoordinates(pos.Point, origin);
            }
            var score = EntryScore(midpoint, release, pathIndex, config, hasOtherReferences,
                referenceTree, allReferenceBounds, sheetBoundary, preparedSheet);
            if (!double.IsFinite(score)) continue;
            Consider(new(midpoint, RouteGeometryHelper.Quantize(midpoint), false, segmentIndex,
                RouteGeometryHelper.Quantize(score)));
        }

        return best;
    }

    private static RouteGeometryHelper.QuantizedRoute BuildCollinearMidpointQuantizedRoute(
        RouteGeometryHelper.QuantizedRoute baseQuantized, int segmentIndex, Point2 quantizedMidpoint)
    {
        var openCount = baseQuantized.SegmentLengths.Length;
        var points = ImmutableArray.CreateBuilder<Point2>(openCount + 2);
        var lengths = ImmutableArray.CreateBuilder<double>(openCount + 1);
        points.Add(quantizedMidpoint);
        for (var offset = 1; offset <= openCount; offset++)
            points.Add(baseQuantized.Points[(segmentIndex + offset) % openCount]);
        points.Add(quantizedMidpoint);

        var firstLen = RouteGeometryHelper.Distance(quantizedMidpoint, points[1]);
        var lastLen = RouteGeometryHelper.Distance(points[openCount], quantizedMidpoint);
        lengths.Add(firstLen);
        var perimeter = firstLen;
        for (var offset = 1; offset < openCount; offset++)
        {
            var len = baseQuantized.SegmentLengths[(segmentIndex + offset) % openCount];
            lengths.Add(len);
            perimeter += len;
        }
        lengths.Add(lastLen);
        perimeter += lastLen;
        return new(points.MoveToImmutable(), lengths.MoveToImmutable(), perimeter);
    }

    private static bool IsBetterEntry(EntryChoice candidate, EntryChoice current)
    {
        var cmp = candidate.QuantizedScore.CompareTo(current.QuantizedScore);
        if (cmp != 0) return cmp > 0;
        if (candidate.IsVertex != current.IsVertex) return candidate.IsVertex;
        cmp = candidate.QuantizedPoint.X.CompareTo(current.QuantizedPoint.X);
        if (cmp != 0) return cmp < 0;
        cmp = candidate.QuantizedPoint.Y.CompareTo(current.QuantizedPoint.Y);
        if (cmp != 0) return cmp < 0;
        cmp = candidate.Point.X.CompareTo(current.Point.X);
        if (cmp != 0) return cmp < 0;
        cmp = candidate.Point.Y.CompareTo(current.Point.Y);
        if (cmp != 0) return cmp < 0;
        return candidate.SegmentIndex < current.SegmentIndex;
    }

    private static double EntryScore(Point2 start, Point2? release, int pathIndex,
        ConversionConfig config, bool hasOtherReferences, STRtree<ReferenceBoundary> referenceTree,
        Envelope allReferenceBounds, Geometry? sheetBoundary, IPreparedGeometry? preparedSheet)
    {
        var startScore = PointSafetyScore(start, pathIndex, hasOtherReferences, referenceTree,
            allReferenceBounds, sheetBoundary, preparedSheet);
        if (!double.IsFinite(startScore)) return double.NaN;
        if (config.Machining.EntryMode != EntryMode.Ramp) return startScore;
        if (release is not { } releasePoint) return double.NaN;
        var releaseScore = PointSafetyScore(releasePoint, pathIndex, hasOtherReferences, referenceTree,
            allReferenceBounds, sheetBoundary, preparedSheet);
        return double.IsFinite(releaseScore) ? Math.Min(startScore, releaseScore) : double.NaN;
    }

    private static double PointSafetyScore(Point2 point, int pathIndex, bool hasOtherReferences,
        STRtree<ReferenceBoundary> referenceTree, Envelope allReferenceBounds,
        Geometry? sheetBoundary, IPreparedGeometry? preparedSheet)
    {
        var pointGeometry = Factory.CreatePoint(new Coordinate(point.X, point.Y));
        var score = double.PositiveInfinity;
        if (sheetBoundary is not null && preparedSheet is not null)
        {
            var distance = sheetBoundary.Distance(pointGeometry);
            if (!preparedSheet.Covers(pointGeometry))
                return -distance;
            score = distance;
        }
        if (!hasOtherReferences) return score;

        if (double.IsFinite(score))
        {
            foreach (var reference in referenceTree.Query(ExpandedEnvelope(pointGeometry, score)))
            {
                if (reference.ProfileIndex == pathIndex) continue;
                score = Math.Min(score, reference.Boundary.Distance(pointGeometry));
            }
            return score;
        }

        var combined = new Envelope(allReferenceBounds);
        combined.ExpandToInclude(point.X, point.Y);
        var limit = Math.Sqrt(combined.Width * combined.Width + combined.Height * combined.Height) + 1;
        var radius = Math.Max(1.0, limit * 0.05);
        var searchedRadius = 0d;
        while (double.IsPositiveInfinity(score))
        {
            searchedRadius = radius;
            foreach (var reference in referenceTree.Query(ExpandedEnvelope(pointGeometry, radius)))
            {
                if (reference.ProfileIndex == pathIndex) continue;
                score = Math.Min(score, reference.Boundary.Distance(pointGeometry));
            }
            if (radius >= limit) break;
            radius = Math.Min(limit, radius * 2);
        }
        if (double.IsFinite(score) && score > searchedRadius)
        {
            foreach (var reference in referenceTree.Query(ExpandedEnvelope(pointGeometry, score)))
            {
                if (reference.ProfileIndex == pathIndex) continue;
                score = Math.Min(score, reference.Boundary.Distance(pointGeometry));
            }
        }
        return score;
    }

    private static ImmutableArray<Point2> RotateAtVertex(IReadOnlyList<Point2> points, int vertexIndex)
    {
        var openCount = points.Count - 1;
        var result = ImmutableArray.CreateBuilder<Point2>(openCount + 1);
        for (var offset = 0; offset < openCount; offset++)
            result.Add(points[(vertexIndex + offset) % openCount]);
        result.Add(result[0]);
        return result.ToImmutable();
    }

    private static ImmutableArray<Point2> RotateAtSegmentMidpoint(IReadOnlyList<Point2> points,
        int segmentIndex, Point2 midpoint)
    {
        var openCount = points.Count - 1;
        var result = ImmutableArray.CreateBuilder<Point2>(openCount + 2);
        result.Add(midpoint);
        for (var offset = 1; offset <= openCount; offset++)
            result.Add(points[(segmentIndex + offset) % openCount]);
        result.Add(midpoint);
        return result.ToImmutable();
    }

    private static Point2 ToCadCoordinates(Point2 relative, Point2 origin) =>
        new(CleanZero(relative.X + origin.X), CleanZero(relative.Y + origin.Y));

    private static ToolpathPlan MakePlan(PlanningRequest request, ImmutableArray<Toolpath> paths,
        ImmutableArray<FinishedProfile> finished, Point2 origin, ImmutableArray<Diagnostic> diagnostics)
    {
        var bounds = Bounds2.FromPoints(paths.SelectMany(p => p.Points));
        var stats = new Dictionary<string, double>
        {
            ["source_contour_count"] = paths.Length,
            ["toolpath_count"] = paths.Length,
            ["total_length_mm"] = paths.Sum(p => p.Length),
            ["width_mm"] = bounds.Width,
            ["height_mm"] = bounds.Height,
            ["net_offset_mm"] = request.Config.NetToolOffset,
        };
        return new(request, paths, finished, origin, diagnostics, stats.ToImmutableDictionary());
    }

    private static Diagnostic Failure(string code, string message, string field, string? remedy, params string[] contourIds)
        => new(code, message, DiagnosticSeverity.Error, contourIds.FirstOrDefault(), RelatedField: field,
            RelatedContourIds: contourIds.ToImmutableArray(), Remedy: remedy);

    /// <summary>The physical finished edge, before applying the cutter radius.</summary>
    public static Geometry FinishedEdge(Polygon source, double allowance, bool inside) =>
        Offset(source, inside ? allowance : -allowance);

    private static Geometry Offset(Polygon polygon, double distance)
    {
        Geometry geometry = Math.Abs(distance) <= 1e-12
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

    private static List<Polygon> Polygons(Geometry geometry)
    {
        var result = new List<Polygon>();
        CollectPolygons(geometry, result);
        return result;
    }

    private static void CollectPolygons(Geometry geometry, List<Polygon> result)
    {
        if (geometry is Polygon polygon)
        {
            if (!polygon.IsEmpty) result.Add(polygon);
        }
        else if (geometry is GeometryCollection collection)
        {
            for (var i = 0; i < collection.NumGeometries; i++)
                CollectPolygons(collection.GetGeometryN(i), result);
        }
    }

    private static bool LosesNarrowFeature(Polygon finished, Polygon centre, double radius, bool inside)
    {
        var reconstructed = Polygons(Offset(centre, inside ? radius : -radius));
        if (reconstructed.Count != 1) return true;
        var difference = inside
            ? finished.Difference(reconstructed[0])
            : reconstructed[0].Difference(finished);
        var areaTolerance = Math.Max(1e-6, radius * radius * 2e-4);
        foreach (var component in Polygons(difference))
        {
            if (component.Area <= areaTolerance) continue;
            // Sub-resolution slivers can connect separate corner remnants.
            // Measure the surviving regions individually after removing those connections.
            var significantRegions = BufferOp.Buffer(component, -AxisResolution / 2, new BufferParameters(16));
            foreach (var region in Polygons(significantRegions))
            {
                var bounds = region.EnvelopeInternal;
                if (region.Area > radius * radius * 0.25 ||
                    Math.Max(bounds.Width, bounds.Height) > radius * 2 + AxisResolution)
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
        const double threshold = AxisResolution + 1e-6;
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

    private static Envelope ExpandedEnvelope(Geometry geometry, double distance)
    {
        var envelope = new Envelope(geometry.EnvelopeInternal);
        envelope.ExpandBy(distance);
        return envelope;
    }

    private static double CleanZero(double value) => Math.Abs(value) < 5e-12 ? 0 : value;
}
