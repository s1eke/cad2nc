using System.Collections.Immutable;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

/// <summary>Plans explicitly classified contours as pre-compensated cutter-centre routes.</summary>
public static class ToolpathPlanner
{
    public const int MaxSelectedContours = 2_000;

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
                (sheetId is null && contour.Id == configuredSheetId && SheetGeometry.IsSheetRectangle(contour));
            var selection = request.Selection.GetValueOrDefault(contour.Id) ?? new ContourSelection(!contour.IsOuterCandidate && !isSheet, contour.DefaultCutSide);
            if (!Enum.IsDefined(selection.Side))
                throw new ToolpathGenerationException($"轮廓 {contour.Id} 的加工侧无效。");
            return new PlanningSource(contour, contour.Geometry, selection, isSheet);
        }).ToArray();

        var diagnostics = request.Document.Diagnostics.ToBuilder();
        var selectedCandidates = sources.Where(s => s.Selection.Included).ToArray();
        if (selectedCandidates.Length > MaxSelectedContours)
            throw new ToolpathGenerationException($"选择了 {selectedCandidates.Length} 个轮廓，最多允许 {MaxSelectedContours} 个，未生成 NC。");

        StableSheet? stableSheet = null;
        if (selectedCandidates.Length != 0 && request.Config.Machining.PrioritizePartStability)
            stableSheet = StableEntryOptimizer.ResolveStableSheet(request, diagnostics);

        var selected = request.Config.Machining.PrioritizePartStability
            ? selectedCandidates
                .OrderBy(s => StableEntryOptimizer.StabilityRank(s, stableSheet))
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
            var sourceTree = new STRtree<PlanningSource>();
            foreach (var source in sources) sourceTree.Insert(source.Geometry.EnvelopeInternal, source);
            sourceTree.Build();

            ClearanceValidator.AddNestedOutsideWarnings(sourceTree, selected, diagnostics, cancellationToken);

            var config = request.Config;
            var (profiles, rawPaths, failures) = OffsetCalculator.ComputeRawToolpaths(selected, config, cancellationToken);
            if (failures.Count != 0)
                throw new ToolpathGenerationException($"部分选中轮廓无法加工，未生成部分 NC：{string.Join("；", failures.Select(d => d.Message))}。", failures);

            failures = ClearanceValidator.OutsideClearanceFailures(sources, sourceTree, profiles, config.Tool.Diameter, cancellationToken);
            if (failures.Count != 0)
                throw new ToolpathGenerationException($"外轮廓的加工侧或刀具间隙不满足要求，未生成部分 NC：{string.Join("；", failures.Select(d => d.Message))}。", failures);

            failures = ClearanceValidator.InsideRelationshipFailures(sourceTree, profiles, config, cancellationToken);
            if (failures.Count != 0)
                throw new ToolpathGenerationException($"内孔未被安全包含，未生成部分 NC：{string.Join("；", failures.Select(d => d.Message))}。", failures);

            if (rawPaths.Count == 0) throw new ToolpathGenerationException("选中的轮廓均未产生可加工刀路。");

            var origin = fixedOrigin ?? new Point2(rawPaths.Min(p => p.Points.Min(c => c.X)), rawPaths.Min(p => p.Points.Min(c => c.Y)));
            if (config.Machining.PrioritizePartStability)
                rawPaths = StableEntryOptimizer.ChooseStableEntries(rawPaths, profiles, stableSheet, origin, config, diagnostics, cancellationToken);

            var normalized = rawPaths.Select(path => path with
            {
                Points = path.Points.Select(p => new Point2(GeometryMath.CleanZero(p.X - origin.X), GeometryMath.CleanZero(p.Y - origin.Y))).ToImmutableArray(),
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
    public static IReadOnlyList<Contour> FindSheetCandidates(CadDocument document) =>
        SheetGeometry.FindSheetCandidates(document);

    public static Contour ResolveSheetContour(CadDocument document, WorkpieceSetup? workpiece = null)
    {
        if (!string.IsNullOrWhiteSpace(workpiece?.SheetContourId))
        {
            var contour = document.Contours.FirstOrDefault(c => c.Id == workpiece.SheetContourId);
            if (contour is not null && SheetGeometry.IsSheetRectangle(contour)) return contour;
            throw new ToolpathGenerationException("指定母板不存在或不是轴向矩形，请重新指定母板或手动原点。",
                [Failure("plan.sheet_origin", "指定母板不存在或不是轴向矩形", "SheetContourId",
                    "请切换到高级模式指定母板轮廓，或将原点模式改为“刀路左下角 / 手动原点”。")]);
        }
        var candidates = SheetGeometry.FindSheetCandidates(document);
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

    public static bool IsSheetRectangle(Contour contour) => SheetGeometry.IsSheetRectangle(contour);

    /// <summary>The physical finished edge, before applying the cutter radius.</summary>
    public static Geometry FinishedEdge(Polygon source, double allowance, bool inside) =>
        OffsetCalculator.FinishedEdge(source, allowance, inside);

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

    internal static Diagnostic Failure(string code, string message, string field, string? remedy, params string[] contourIds)
        => new(code, message, DiagnosticSeverity.Error, contourIds.FirstOrDefault(), RelatedField: field,
            RelatedContourIds: contourIds.ToImmutableArray(), Remedy: remedy);
}
