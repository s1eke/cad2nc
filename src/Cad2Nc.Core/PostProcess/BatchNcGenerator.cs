using System.Collections.Immutable;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

/// <summary>One independently generated and validated NC program for one physical motherboard.</summary>
public sealed record BatchNcProgram(
    string SheetContourId,
    string SuggestedFileName,
    NcProgramResult Result)
{
    public ToolpathPlan Plan => Result.Plan;
    public string Code { get; init; } = Result.Code;
    public NcPlaybackProgram Playback => Result.Playback;
    public int RouteCount => Plan.Toolpaths.Length;
}

/// <summary>Result of splitting a CAD document into motherboard-scoped NC programs.</summary>
public sealed record BatchNcGenerationResult(
    ImmutableArray<BatchNcProgram> Programs,
    ImmutableArray<Diagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
    public bool Succeeded => !HasErrors && !Programs.IsDefaultOrEmpty && Programs.Length > 0;
}

/// <summary>
/// Splits one drawing containing multiple physical stock rectangles into independent NC
/// programs. Each planner invocation sees only its own stock and the contours it contains,
/// so clearances and nesting cannot accidentally cross a board boundary.
/// </summary>
public static class BatchNcGenerator
{
    public static BatchNcGenerationResult Generate(
        CadDocument document,
        ConversionConfig config,
        IReadOnlyDictionary<string, ContourSelection>? selection = null,
        string? fileStem = null,
        long revision = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        var seenDiagnostics = new HashSet<(string Code, string Message, DiagnosticSeverity Severity,
            string? ContourId, bool RequiresConfirmation, int Count, string? RelatedField,
            string ContourIdsKey, string? Remedy)>();
        void AddUniqueDiagnostic(Diagnostic diagnostic)
        {
            var key = (diagnostic.Code, diagnostic.Message, diagnostic.Severity,
                diagnostic.ContourId, diagnostic.RequiresConfirmation, diagnostic.Count,
                diagnostic.RelatedField, string.Join("\0", diagnostic.ContourIds), diagnostic.Remedy);
            if (seenDiagnostics.Add(key)) diagnostics.Add(diagnostic);
        }
        foreach (var diagnostic in document.Diagnostics) AddUniqueDiagnostic(diagnostic);

        var sheets = SheetGeometry.FindSheetCandidates(document);
        if (sheets.Count == 0)
        {
            AddUniqueDiagnostic(new("batch.no_sheets", "未找到可用于分板的轴向矩形母板。", DiagnosticSeverity.Error,
                RelatedField: "SheetContourId",
                Remedy: "请确认图纸包含轴向矩形母板轮廓，或切换到高级模式手动指定母板或单板原点。"));
            return new([], diagnostics.ToImmutable());
        }

        var defaultSelection = document.DefaultSelection;
        var sheetIds = sheets.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var groups = sheets.ToDictionary(sheet => sheet.Id,
            _ => new List<Contour>(), StringComparer.Ordinal);
        var sheetGeometry = sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Geometry,
            StringComparer.Ordinal);
        var preparedSheets = sheets.ToDictionary(sheet => sheet.Id,
            sheet => PreparedGeometryFactory.Prepare(sheetGeometry[sheet.Id]), StringComparer.Ordinal);

        var sheetIndex = new STRtree<int>();
        for (var i = 0; i < sheets.Count; i++)
            sheetIndex.Insert(sheetGeometry[sheets[i].Id].EnvelopeInternal, i);
        sheetIndex.Build();

        foreach (var contour in document.Contours.Where(c => !sheetIds.Contains(c.Id)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contourGeometry = contour.Geometry;
            var contourEnvelope = contourGeometry.EnvelopeInternal;
            var matches = sheetIndex.Query(contourEnvelope).Order().Select(i => sheets[i]).Where(sheet =>
                sheetGeometry[sheet.Id].EnvelopeInternal.Covers(contourEnvelope) &&
                preparedSheets[sheet.Id].Covers(contourGeometry)).ToArray();
            if (matches.Length == 1)
            {
                groups[matches[0].Id].Add(contour);
            }
            else if (matches.Length == 0)
            {
                var requested = selection?.GetValueOrDefault(contour.Id) ?? defaultSelection[contour.Id];
                if (requested.Included)
                    AddUniqueDiagnostic(new("batch.unassigned_contour", $"轮廓 {contour.Id} 不在任何母板内，无法确定输出文件。",
                        DiagnosticSeverity.Error, contour.Id, RelatedField: "SheetContourId",
                        Remedy: "请切换到高级模式取消勾选母板外的轮廓，或检查母板边界是否完整覆盖所有零件。"));
            }
            else
            {
                AddUniqueDiagnostic(new("batch.ambiguous_contour", $"轮廓 {contour.Id} 同时位于多个母板内，无法自动分组。",
                    DiagnosticSeverity.Error, contour.Id, RelatedField: "SheetContourId",
                    RelatedContourIds: matches.Select(s => s.Id).ToImmutableArray(),
                    Remedy: "请检查图纸中重叠的母板框，或切换到高级模式单板指定母板生成。"));
            }
        }

        for (var i = 0; i < sheets.Count; i++)
        foreach (var j in sheetIndex.Query(sheetGeometry[sheets[i].Id].EnvelopeInternal).Where(j => j > i).Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sheetGeometry[sheets[i].Id].Intersection(sheetGeometry[sheets[j].Id]).Area > GeometryTolerances.OverlappingSheetAreaEpsilon)
                AddUniqueDiagnostic(new("batch.overlapping_sheets",
                    $"母板 {sheets[i].Id}/{sheets[j].Id} 相交，无法安全分组。", DiagnosticSeverity.Error,
                    RelatedField: "SheetContourId", RelatedContourIds: [sheets[i].Id, sheets[j].Id],
                    Remedy: "请在 CAD 图纸中分离重叠的母板边界，或切换到高级模式单板指定母板生成。"));
        }

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new([], diagnostics.ToImmutable());

        var programs = ImmutableArray.CreateBuilder<BatchNcProgram>();
        var stem = SanitizeStem(fileStem ?? Path.GetFileNameWithoutExtension(document.SourcePath));
        if (string.IsNullOrEmpty(stem)) stem = "cad2nc";

        foreach (var sheet in sheets.OrderBy(s => s.Id, NaturalIdComparer.Instance))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contours = groups[sheet.Id];
            var scopedContours = ImmutableArray.CreateBuilder<Contour>(contours.Count + 1);
            scopedContours.Add(sheet);
            scopedContours.AddRange(contours);
            var scopedDocument = document with
            {
                SourceHash = document.SourceHash + "/sheet/" + sheet.Id,
                Contours = scopedContours.ToImmutable(),
            };
            var selected = ImmutableDictionary.CreateBuilder<string, ContourSelection>(StringComparer.Ordinal);
            selected[sheet.Id] = new(false, CutSide.Outside);
            foreach (var contour in contours)
                selected[contour.Id] = selection?.GetValueOrDefault(contour.Id)
                    ?? defaultSelection[contour.Id];

            var setup = new WorkpieceSetup { SheetContourId = sheet.Id };
            var request = new PlanningRequest(scopedDocument, config, selected.ToImmutable(), revision, setup);
            try
            {
                var plan = ToolpathPlanner.Generate(request, cancellationToken);
                if (plan.Toolpaths.IsEmpty)
                {
                    AddUniqueDiagnostic(new("batch.empty_board", $"母板 {sheet.Id} 没有选中的可加工轮廓。",
                        DiagnosticSeverity.Warning, sheet.Id, RelatedField: "Contours"));
                    continue;
                }
                foreach (var diagnostic in plan.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Error))
                    AddUniqueDiagnostic(diagnostic);
                var generated = NcGenerator.GenerateResult(plan, cancellationToken);
                var index = programs.Count + 1;
                programs.Add(new(sheet.Id, $"{stem}_{index:00}.nc", generated));
            }
            catch (ToolpathGenerationException error)
            {
                foreach (var diagnostic in error.Diagnostics) AddUniqueDiagnostic(diagnostic);
                AddUniqueDiagnostic(new("batch.board_failed", $"母板 {sheet.Id} 生成失败：{error.Message}",
                    DiagnosticSeverity.Error, sheet.Id, RelatedField: "SheetContourId"));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                AddUniqueDiagnostic(new("batch.board_failed", $"母板 {sheet.Id} 生成失败：{error.Message}",
                    DiagnosticSeverity.Error, sheet.Id, RelatedField: "SheetContourId"));
            }
        }

        return new(programs.ToImmutable(), diagnostics.ToImmutable());
    }

    /// <summary>
    /// Writes every program batch-atomically: validates all targets upfront, stages all temporary
    /// files on disk first, moves them into place while backing up any pre-existing destinations,
    /// and rolls back all committed files if any move fails.
    /// </summary>
    public static ImmutableArray<string> Write(string directory, BatchNcGenerationResult result) =>
        WriteCore(directory, result, static (source, destination) => File.Move(source, destination, overwrite: true));

    internal static ImmutableArray<string> WriteCore(
        string directory,
        BatchNcGenerationResult result,
        Action<string, string> moveFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(moveFile);
        if (result.HasErrors) throw new InvalidOperationException("批量刀路包含错误，未写出任何 NC 文件。");
        if (!result.Succeeded) throw new InvalidOperationException("没有可写出的 NC 文件。");

        var fullDirectory = Path.GetFullPath(directory);
        var entries = new List<(string Target, string FormattedCode, string TempPath)>(result.Programs.Length);
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var program in result.Programs)
        {
            ArgumentNullException.ThrowIfNull(program);
            ArgumentNullException.ThrowIfNull(program.Plan);
            ArgumentNullException.ThrowIfNull(program.Code);
            program.Plan.Config.Validate();
            var candidatePath = Path.Combine(fullDirectory, program.SuggestedFileName);
            var target = NcGenerator.ValidateOutputPath(candidatePath, program.Plan);
            if (!seenTargets.Add(target))
                throw new InvalidOperationException($"批量输出存在重复的目标文件：{Path.GetFileName(target)}。");
            if (program.Code != program.Result.Code)
            {
                NcGenerator.StrictAscii.GetByteCount(program.Code);
                throw new InvalidDataException("预览内容已被修改，请重新生成批量程序。");
            }
            var formatted = program.Result.MachineCode;
            var targetDir = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(targetDir))
                throw new ArgumentException("目标文件路径不能是根目录。", nameof(directory));
            var tempPath = Path.Combine(targetDir, $".cad2nc.{Guid.NewGuid():N}.tmp");
            entries.Add((target, formatted, tempPath));
        }

        Directory.CreateDirectory(fullDirectory);
        var stagedTemps = new List<string>(entries.Count);
        var committed = new List<(string Target, string? BackupPath)>(entries.Count);
        var backups = new List<string>(entries.Count);

        try
        {
            // Phase 1: Stage and flush every temporary file before touching any destination.
            foreach (var entry in entries)
            {
                var targetDir = Path.GetDirectoryName(entry.Target)!;
                Directory.CreateDirectory(targetDir);
                // Track before writing so partial temp files created prior to an encoding/IO error are also deleted.
                stagedTemps.Add(entry.TempPath);
                AtomicFile.WriteTemporaryFile(entry.TempPath, entry.FormattedCode, NcGenerator.StrictAscii);
            }

            // Phase 2: Move each staged file into place, backing up any pre-existing target so
            // mid-batch failures can restore the entire directory to its pre-write state.
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                string? backupPath = null;
                if (File.Exists(entry.Target))
                {
                    backupPath = Path.Combine(Path.GetDirectoryName(entry.Target)!, $".cad2nc.{Guid.NewGuid():N}.bak");
                    File.Move(entry.Target, backupPath, overwrite: true);
                    backups.Add(backupPath);
                }
                try
                {
                    moveFile(entry.TempPath, entry.Target);
                    committed.Add((entry.Target, backupPath));
                }
                catch
                {
                    // Restore the current target's backup if the move failed after backing it up.
                    if (backupPath is not null && File.Exists(backupPath))
                    {
                        try { File.Move(backupPath, entry.Target, overwrite: true); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    throw;
                }
            }

            // Phase 3: All files are committed; remove temporary backups.
            foreach (var backup in backups) AtomicFile.TryDelete(backup);

            return entries.Select(e => e.Target).ToImmutableArray();
        }
        catch
        {
            // Roll back all committed destinations in reverse order.
            for (var i = committed.Count - 1; i >= 0; i--)
            {
                var (target, backupPath) = committed[i];
                if (backupPath is not null && File.Exists(backupPath))
                {
                    try { File.Move(backupPath, target, overwrite: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                else
                {
                    AtomicFile.TryDelete(target);
                }
            }
            // Remove any leftover staged temp files and backups.
            foreach (var temp in stagedTemps) AtomicFile.TryDelete(temp);
            foreach (var backup in backups) AtomicFile.TryDelete(backup);
            throw;
        }
    }

    private static string SanitizeStem(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Where(c => !invalid.Contains(c)).ToArray()).Trim();
    }

    private sealed class NaturalIdComparer : IComparer<string>
    {
        public static readonly NaturalIdComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            var ix = 0; var iy = 0;
            while (ix < x.Length && iy < y.Length)
            {
                if (char.IsAsciiDigit(x[ix]) && char.IsAsciiDigit(y[iy]))
                {
                    var sx = ix; while (ix < x.Length && char.IsAsciiDigit(x[ix])) ix++;
                    var sy = iy; while (iy < y.Length && char.IsAsciiDigit(y[iy])) iy++;
                    var nx = x.AsSpan(sx, ix - sx).TrimStart('0');
                    var ny = y.AsSpan(sy, iy - sy).TrimStart('0');
                    var cmp = nx.Length.CompareTo(ny.Length);
                    if (cmp != 0) return cmp;
                    cmp = nx.CompareTo(ny, StringComparison.Ordinal);
                    if (cmp != 0) return cmp;
                    cmp = (ix - sx).CompareTo(iy - sy);
                    if (cmp != 0) return cmp;
                }
                else
                {
                    var cmp = x[ix].CompareTo(y[iy]);
                    if (cmp != 0) return cmp;
                    ix++; iy++;
                }
            }
            return x.Length != y.Length
                ? x.Length.CompareTo(y.Length)
                : StringComparer.Ordinal.Compare(x, y);
        }
    }
}
