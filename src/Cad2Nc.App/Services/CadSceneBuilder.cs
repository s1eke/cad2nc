using Cad2Nc.App.Controls;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;

namespace Cad2Nc.App.Services;

/// <summary>
/// Projects the active <see cref="WorkbenchSession"/> state into <see cref="CadCanvas"/> scene geometry,
/// caching keys so redundant rebuilds are skipped.
/// </summary>
internal sealed class CadSceneBuilder
{
    private CadDocument? _sceneDocument;
    private NcDocument? _sceneNcDocument;
    private ToolpathPlan? _scenePlan;
    private BatchNcGenerationResult? _sceneBatchResult;
    private NcPlaybackProgram? _sceneGeneratedPlayback;
    private WorkpieceSetup? _sceneWorkpiece;
    private OriginMode? _sceneOriginMode;
    private string _sceneSelection = "";

    public ScenePoint DisplayOrigin { get; private set; }

    public void SyncScene(CadCanvas preview, WorkbenchViewModel viewModel, bool fit)
    {
        var session = viewModel.Session;
        preview.IsPlanStale = session.HasStalePlan && !session.IsNcDocument;

        if (session.NcDocument is { } external)
        {
            if (ReferenceEquals(external, _sceneNcDocument)) return;
            _sceneNcDocument = external;
            _sceneDocument = null;
            _scenePlan = null;
            _sceneBatchResult = null;
            _sceneGeneratedPlayback = null;
            DisplayOrigin = new ScenePoint(0, 0);
            preview.Origin = DisplayOrigin;
            preview.OriginLabel = external.Program?.WorkCoordinateSystem ?? "NC";

            var ncPaths = new List<ScenePath>();
            var points = new List<ScenePoint>();
            ScenePathKind? kind = null;
            void Flush()
            {
                if (points.Count > 0 && kind is { } pathKind)
                    ncPaths.Add(new("NC", points.ToArray(), pathKind));
                points.Clear();
            }

            if (external.Program is { } program)
            {
                foreach (var motion in program.Motions)
                {
                    var nextKind = motion.Kind == NcMotionKind.Rapid ? ScenePathKind.Rapid : ScenePathKind.Toolpath;
                    var first = new ScenePoint(motion.Start.X, motion.Start.Y);
                    if (nextKind != kind || points.Count >= 8192 || (points.Count > 0 && points[^1] != first)) Flush();
                    kind = nextKind;
                    foreach (var point in motion.GetPreviewPoints())
                    {
                        var xy = new ScenePoint(point.X, point.Y);
                        if (points.Count == 0 || points[^1] != xy) points.Add(xy);
                    }
                }
            }
            Flush();
            if (ncPaths.Count == 0 && external.Program?.InitialPosition is { } initial)
                ncPaths.Add(new("NC", [new ScenePoint(initial.X, initial.Y)], ScenePathKind.Rapid));

            preview.EmptyTitle = external.PlaybackError is null ? "未找到可绘制的运动" : "此程序暂不支持轨迹预览";
            preview.EmptySubtitle = "可在程序详情中查看原文、参数与解析提示";
            preview.SetFocused([]);
            preview.SetScene(ncPaths, true);
            return;
        }

        _sceneNcDocument = null;
        preview.EmptyTitle = "打开图纸，开始加工";
        preview.EmptySubtitle = "打开 DWG / DXF 生成刀路，或打开 NC 查看轨迹";

        var document = session.Document;
        if (document is null)
        {
            _sceneDocument = null;
            _scenePlan = null;
            _sceneBatchResult = null;
            _sceneGeneratedPlayback = null;
            preview.SetScene([], false);
            return;
        }

        var plan = session.Plan;
        var batchResult = session.BatchResult;
        var generatedProgram = session.Playback.Program ??
            (!session.IsBatchMode && ReferenceEquals(_scenePlan, plan) ? _sceneGeneratedPlayback : null);
        var selection = string.Join(";", session.Contours.Where(c => c.IsIncluded).Select(c => c.Id));
        if (!fit && ReferenceEquals(_sceneDocument, document) && ReferenceEquals(_scenePlan, plan) &&
            ReferenceEquals(_sceneBatchResult, batchResult) && selection == _sceneSelection &&
            ReferenceEquals(_sceneGeneratedPlayback, generatedProgram) && _sceneWorkpiece == session.Workpiece &&
            _sceneOriginMode == session.Config.OriginMode)
        {
            return;
        }

        _sceneDocument = document;
        _scenePlan = plan;
        _sceneBatchResult = batchResult;
        _sceneSelection = selection;
        _sceneGeneratedPlayback = generatedProgram;
        _sceneWorkpiece = session.Workpiece;
        _sceneOriginMode = session.Config.OriginMode;

        var paths = new List<ScenePath>();
        var rows = session.Contours.ToDictionary(c => c.Id);
        var batchSheetIds = batchResult?.Succeeded == true
            ? batchResult.Programs.Select(program => program.SheetContourId).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        foreach (var c in document.Contours)
        {
            paths.Add(new ScenePath(
                c.Id,
                c.Points.Select(p => new ScenePoint(p.X, p.Y)).ToArray(),
                c.Id == session.Workpiece.SheetContourId || c.IsOuterCandidate ? ScenePathKind.Stock : ScenePathKind.Source,
                rows.GetValueOrDefault(c.Id)?.IsIncluded ?? false,
                HitTestInterior: batchSheetIds.Contains(c.Id)));
        }

        if (batchResult?.Succeeded == true && !batchResult.Programs.IsDefaultOrEmpty)
        {
            DisplayOrigin = new ScenePoint(0, 0);
            foreach (var program in batchResult.Programs)
            {
                foreach (var profile in program.Plan.FinishedProfiles)
                    paths.Add(new ScenePath(profile.ContourId, profile.Points.Select(p => new ScenePoint(p.X, p.Y)).ToArray(), ScenePathKind.Finished));
                var order = 0;
                foreach (var toolpath in program.Plan.Toolpaths)
                {
                    var points = toolpath.Points.Select(p => new ScenePoint(p.X + program.Plan.Origin.X, p.Y + program.Plan.Origin.Y)).ToArray();
                    if (points.Length < 2) continue;
                    paths.Add(new ScenePath($"{program.SheetContourId}:{toolpath.ContourId}", points, ScenePathKind.Toolpath, true, ++order));
                }
                var seen = new HashSet<(ScenePoint Start, ScenePoint End)>();
                foreach (var motion in program.Playback.Motions.Where(m => m.Kind == NcMotionKind.Rapid))
                {
                    var start = new ScenePoint(motion.Start.X + program.Plan.Origin.X, motion.Start.Y + program.Plan.Origin.Y);
                    var end = new ScenePoint(motion.End.X + program.Plan.Origin.X, motion.End.Y + program.Plan.Origin.Y);
                    if (start != end && seen.Add((start, end)))
                        paths.Add(new ScenePath($"{program.SheetContourId}:NC RAPID", [start, end], ScenePathKind.Rapid));
                }
            }
            preview.OriginLabel = "多母板 │ 各板 G54";
        }
        else if (plan is not null && plan.Request.Document.Id == document.Id)
        {
            DisplayOrigin = new ScenePoint(plan.Origin.X, plan.Origin.Y);
            foreach (var profile in plan.FinishedProfiles)
                paths.Add(new ScenePath(profile.ContourId, profile.Points.Select(p => new ScenePoint(p.X, p.Y)).ToArray(), ScenePathKind.Finished));
            var order = 0;
            foreach (var path in plan.Toolpaths)
            {
                var points = path.Points.Select(p => new ScenePoint(p.X + plan.Origin.X, p.Y + plan.Origin.Y)).ToArray();
                if (points.Length < 2) continue;
                paths.Add(new ScenePath(path.ContourId, points, ScenePathKind.Toolpath, true, ++order));
            }
            if (generatedProgram is not null)
            {
                var seen = new HashSet<(ScenePoint Start, ScenePoint End)>();
                foreach (var motion in generatedProgram.Motions.Where(m => m.Kind == NcMotionKind.Rapid))
                {
                    var start = new ScenePoint(motion.Start.X + plan.Origin.X, motion.Start.Y + plan.Origin.Y);
                    var end = new ScenePoint(motion.End.X + plan.Origin.X, motion.End.Y + plan.Origin.Y);
                    if (start != end && seen.Add((start, end)))
                        paths.Add(new ScenePath("NC RAPID", [start, end], ScenePathKind.Rapid));
                }
            }
            preview.OriginLabel = "G54";
        }
        else
        {
            var origin = ResolveFixedOrigin(viewModel);
            DisplayOrigin = new ScenePoint(origin?.X ?? 0, origin?.Y ?? 0);
            preview.OriginLabel = origin is null ? "CAD" : "G54";
        }

        preview.Origin = DisplayOrigin;
        preview.SetScene(paths, fit && !session.CurrentView.HasViewport);
        SyncFocus(preview, viewModel);
    }

    public static void SyncFocus(CadCanvas preview, WorkbenchViewModel viewModel)
    {
        IEnumerable<string> ids = viewModel.SelectedContourIds;
        if (viewModel.Session.SelectedBatchProgram is { } selected)
        {
            ids = ids.Concat([selected.SheetContourId]).Concat(
                selected.Plan.Toolpaths.Select(path => $"{selected.SheetContourId}:{path.ContourId}"));
        }
        preview.SetFocused(ids.Distinct(StringComparer.Ordinal));
    }

    private static Point2? ResolveFixedOrigin(WorkbenchViewModel viewModel)
    {
        var session = viewModel.Session;
        if (viewModel.IsMultiBoard) return null;
        if (session.Config.OriginMode == OriginMode.Manual)
            return session.Workpiece.ManualOrigin is { } point && double.IsFinite(point.X) && double.IsFinite(point.Y) ? point : null;
        if (session.Config.OriginMode != OriginMode.SheetLowerLeft || session.Document is not { } document) return null;
        try
        {
            var sheet = ToolpathPlanner.ResolveSheetContour(document, session.Workpiece);
            return new(sheet.Bounds.MinX, sheet.Bounds.MinY);
        }
        catch (Exception e) when (e is ToolpathGenerationException or ArgumentException)
        {
            return null;
        }
    }
}
