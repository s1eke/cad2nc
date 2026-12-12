using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Cad2Nc.Core;

namespace Cad2Nc.Application;

public static class CommandLine
{
    private const string UsageText =
        "CAD2NC --convert <DWG/DXF> --output <NC> [--summary <JSON>] [--config <CONFIG_JSON> | --profile lnc|legacy] [--origin sheet|manual|toolpath] [--origin-x <X> --origin-y <Y>] [--sheet-contour <ID>] [--include-outer] [--split-boards] [--assume-mm] [--accept-import-diagnostics]\nDefault profile: LNC router, board-bottom Z0, 17 mm board, unique rectangular sheet origin required. Leave-skin cutting defaults to 0 mm (one final-depth pass); a positive leaveSkin value generates one leave-skin pass followed by the final pass. --split-boards splits multiple independent motherboard rectangles into one NC per board; with this switch --output is the destination directory. --config and --profile are mutually exclusive. Manual coordinates require --origin manual.\n--accept-converter-diagnostics remains an alias for --accept-import-diagnostics.";

    private static readonly HashSet<string> CliFlags = new(StringComparer.Ordinal)
    {
        "--convert", "--output", "--summary", "--config", "--profile",
        "--origin", "--origin-x", "--origin-y", "--sheet-contour",
        "--include-outer", "--split-boards", "--assume-mm",
        "--accept-import-diagnostics", "--accept-converter-diagnostics",
        "--help", "-h"
    };

    public static bool IsRequested(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Any(a => a is not null && CliFlags.Contains(a));
    }

    private static bool IsOptionToken(string value) =>
        CliFlags.Contains(value) || value.StartsWith("--", StringComparison.Ordinal);

    public static async Task<int> RunAsync(string[] args, TextWriter? output = null, TextWriter? error = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        output ??= Console.Out; error ??= Console.Error;
        if (args.Length == 0)
        {
            await output.WriteLineAsync(UsageText);
            return 2;
        }
        try
        {
            var helpRequested = false;
            var values = new Dictionary<string, string>();
            var switches = new HashSet<string>();
            for (int i = 0; i < args.Length; i++)
            {
                var key = args[i];
                if (key is null) throw new ArgumentException("Argument cannot be null");
                if (key is "--help" or "-h") { helpRequested = true; continue; }
                if (key is "--include-outer" or "--split-boards" or "--assume-mm" or "--accept-import-diagnostics" or "--accept-converter-diagnostics")
                    switches.Add(key);
                else if (key is "--convert" or "--output" or "--summary" or "--config" or "--profile" or "--origin" or "--origin-x" or "--origin-y" or "--sheet-contour")
                {
                    if (++i >= args.Length || args[i] is null || IsOptionToken(args[i]) || !values.TryAdd(key, args[i]))
                        throw new ArgumentException($"Missing or duplicate value: {key}");
                }
                else throw new ArgumentException($"Unknown argument: {key}");
            }
            if (helpRequested)
            {
                await output.WriteLineAsync(UsageText);
                return 0;
            }
            if (!values.ContainsKey("--convert") || !values.ContainsKey("--output"))
                throw new ArgumentException("--convert and --output are required");
            if (values.ContainsKey("--config") && values.ContainsKey("--profile"))
                throw new ArgumentException("--config and --profile are mutually exclusive");

            var config = values.TryGetValue("--config", out var configPath)
                ? ParameterConfigurationStorage.Read(configPath).Config
                : values.GetValueOrDefault("--profile", "lnc").ToLowerInvariant() switch
                {
                    "lnc" => ConfigurationDefaults.Lnc(),
                    "legacy" => ConfigurationDefaults.Legacy(),
                    _ => throw new ArgumentException("--profile must be lnc or legacy")
                };

            if (values.TryGetValue("--origin", out var originMode))
            {
                config = config with
                {
                    OriginMode = originMode.ToLowerInvariant() switch
                    {
                        "sheet" => OriginMode.SheetLowerLeft,
                        "manual" => OriginMode.Manual,
                        "toolpath" => OriginMode.ToolpathMinimum,
                        _ => throw new ArgumentException("--origin must be sheet, manual or toolpath")
                    }
                };
            }

            if (switches.Contains("--split-boards"))
            {
                if (config.OriginMode == OriginMode.Manual)
                    throw new ArgumentException("--split-boards requires --origin sheet or --origin toolpath");
                if (!values.ContainsKey("--origin"))
                    config = config with { OriginMode = OriginMode.SheetLowerLeft };
            }

            WorkpieceSetup workpiece = new();
            if (values.ContainsKey("--origin-x") || values.ContainsKey("--origin-y") || config.OriginMode == OriginMode.Manual)
            {
                if (config.OriginMode != OriginMode.Manual || !values.ContainsKey("--origin-x") || !values.ContainsKey("--origin-y"))
                    throw new ArgumentException("Manual coordinates require --origin manual and both --origin-x and --origin-y");
                double Coordinate(string coordKey) =>
                    double.TryParse(values[coordKey], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
                        ? parsed
                        : throw new ArgumentException($"{coordKey} must be a finite CAD coordinate");
                workpiece = workpiece with { ManualOrigin = new(Coordinate("--origin-x"), Coordinate("--origin-y")) };
            }

            if (values.TryGetValue("--sheet-contour", out var sheetId))
            {
                if (switches.Contains("--split-boards")) throw new ArgumentException("--sheet-contour cannot be combined with --split-boards");
                if (config.OriginMode != OriginMode.SheetLowerLeft) throw new ArgumentException("--sheet-contour requires --origin sheet");
                workpiece = workpiece with { SheetContourId = sheetId };
            }

            config.Validate();
            var source = Path.GetFullPath(values["--convert"]);
            var target = Path.GetFullPath(values["--output"]);
            if (target.Equals(source, StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(target).ToLowerInvariant() is ".dwg" or ".dxf")
                throw new ArgumentException("NC output must not overwrite source CAD");

            string? summary = null;
            if (values.TryGetValue("--summary", out var summaryPath))
            {
                summary = Path.GetFullPath(summaryPath);
                if (!summary.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                    summary.Equals(source, StringComparison.OrdinalIgnoreCase) ||
                    summary.Equals(target, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Summary must be a separate .json file");
            }

            var result = await new CadImporter().LoadAsync(source);
            var documentErrors = result.Document.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            if (documentErrors.Length > 0)
                throw new InvalidOperationException(string.Join("；", documentErrors.Select(d => d.Message)));
            if (result.RequiresUnitsConfirmation && !switches.Contains("--assume-mm"))
                throw new InvalidOperationException("CAD units are unspecified; use --assume-mm only after verification");
            if (result.RequiresDiagnosticsConfirmation &&
                !switches.Contains("--accept-import-diagnostics") &&
                !switches.Contains("--accept-converter-diagnostics"))
                throw new InvalidOperationException("Import diagnostics require CAD comparison; use --accept-import-diagnostics after verification");

            var selection = result.Document.DefaultSelection;
            if (switches.Contains("--include-outer"))
                selection = selection.ToImmutableDictionary(p => p.Key, p => p.Value with { Included = true });
            if (config.OriginMode == OriginMode.SheetLowerLeft && !switches.Contains("--split-boards"))
            {
                var sheet = ToolpathPlanner.ResolveSheetContour(result.Document, workpiece);
                workpiece = workpiece with { SheetContourId = sheet.Id };
                selection = selection.SetItem(sheet.Id, selection[sheet.Id] with { Included = false });
            }

            var coordinator = new MachiningCoordinator();
            var policy = MachiningPolicySummary.Create(config);
            var importerVersion = ImporterVersion();
            var applicationVersion = typeof(CommandLine).Assembly.GetName().Version?.ToString(3);

            Dictionary<string, object?> payload;
            if (switches.Contains("--split-boards"))
            {
                var batch = await coordinator.GenerateBatchAsync(result.Document, config, selection);
                if (!batch.Succeeded)
                {
                    var (message, _) = MachiningCoordinator.FormatBatchFailure(batch);
                    throw new InvalidOperationException(message);
                }
                var outputDirectory = Path.GetExtension(target).Equals(".nc", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(target)
                    : target;
                if (string.IsNullOrWhiteSpace(outputDirectory))
                    throw new ArgumentException("--output must specify a valid destination directory");

                var outputs = BatchNcGenerator.Write(outputDirectory, batch);
                payload = BuildBatchSummaryPayload(
                    source,
                    Path.GetFullPath(outputDirectory),
                    outputs,
                    batch,
                    result.Document,
                    config,
                    policy,
                    importerVersion,
                    applicationVersion);
            }
            else
            {
                var request = new PlanningRequest(result.Document, config, selection, Workpiece: workpiece);
                var single = coordinator.GenerateSingleSync(request);
                single.Write(target);
                payload = BuildSingleSummaryPayload(
                    source,
                    target,
                    result.Document,
                    selection,
                    single.Plan,
                    config,
                    policy,
                    importerVersion,
                    applicationVersion);
            }

            payload["import_summary"] = result.Summary;
            payload["assumed_millimetres"] = result.RequiresUnitsConfirmation;
            payload["accepted_import_diagnostics"] = result.RequiresDiagnosticsConfirmation;
            var json = JsonSerializer.Serialize(payload, TaskStorage.JsonOptions);
            if (summary is not null) AtomicFile.WriteText(summary, json + "\n", new UTF8Encoding(false));
            await output.WriteLineAsync(json);
            return 0;
        }
        catch (Exception e)
        {
            await error.WriteLineAsync($"CAD2NC conversion failed: {e.Message}");
            return 1;
        }
    }

    private static Dictionary<string, object?> BuildSingleSummaryPayload(
        string source,
        string outputPath,
        CadDocument document,
        ImmutableDictionary<string, ContourSelection> selection,
        ToolpathPlan plan,
        ConversionConfig config,
        MachiningPolicySummary policy,
        string importerVersion,
        string? applicationVersion)
    {
        var payload = new Dictionary<string, object?>
        {
            ["source"] = source,
            ["output"] = outputPath,
            ["contours"] = document.Contours.Length,
            ["selected_contours"] = selection.Count(p => p.Value.Included),
            ["cut_sides"] = selection.Where(p => p.Value.Included)
                .ToDictionary(p => p.Key, p => p.Value.Side == CutSide.Inside ? "INSIDE" : "OUTSIDE"),
            ["outer_candidates"] = document.Contours.Where(c => c.IsOuterCandidate).Select(c => c.Id),
            ["request_fingerprint"] = plan.Fingerprint,
            ["toolpaths"] = plan.Toolpaths.Length,
            ["origin"] = new[] { plan.Origin.X, plan.Origin.Y },
            ["stats"] = plan.Stats
        };
        AppendCommonSummaryFields(payload, config, policy, plan.Diagnostics, importerVersion, applicationVersion);
        return payload;
    }

    private static Dictionary<string, object?> BuildBatchSummaryPayload(
        string source,
        string outputDirectory,
        ImmutableArray<string> outputs,
        BatchNcGenerationResult batch,
        CadDocument document,
        ConversionConfig config,
        MachiningPolicySummary policy,
        string importerVersion,
        string? applicationVersion)
    {
        var payload = new Dictionary<string, object?>
        {
            ["source"] = source,
            ["output_directory"] = outputDirectory,
            ["outputs"] = outputs,
            ["programs"] = batch.Programs.Select((p, index) => new
            {
                sheet_contour = p.SheetContourId,
                request_fingerprint = p.Result.Fingerprint,
                output = outputs[index],
                toolpaths = p.Plan.Toolpaths.Length,
                origin = new[] { p.Plan.Origin.X, p.Plan.Origin.Y },
                stats = p.Plan.Stats,
                leave_skin_mm = policy.LeaveSkinMm,
                prioritize_part_stability = policy.PrioritizePartStability,
                layered_cutting = policy.LayeredCutting,
                automatic_safety_layering = policy.AutomaticSafetyLayering,
                cut_order = policy.CutOrder,
                depth_passes = policy.DepthPasses
            }),
            ["contours"] = document.Contours.Length
        };
        AppendCommonSummaryFields(payload, config, policy, batch.Diagnostics, importerVersion, applicationVersion);
        return payload;
    }

    private static void AppendCommonSummaryFields(
        Dictionary<string, object?> payload,
        ConversionConfig config,
        MachiningPolicySummary policy,
        IEnumerable<Diagnostic> diagnostics,
        string importerVersion,
        string? applicationVersion)
    {
        payload["machine_profile"] = config.Machine.Profile.ToString();
        payload["origin_mode"] = config.OriginMode.ToString();
        payload["board_thickness_mm"] = config.Machining.BoardThickness;
        payload["surface_z"] = config.SurfaceZ;
        payload["final_z"] = config.Machining.CuttingDepth;
        payload["leave_skin_mm"] = policy.LeaveSkinMm;
        payload["prioritize_part_stability"] = policy.PrioritizePartStability;
        payload["layered_cutting"] = policy.LayeredCutting;
        payload["automatic_safety_layering"] = policy.AutomaticSafetyLayering;
        payload["depth_passes"] = policy.DepthPasses;
        payload["cut_order"] = policy.CutOrder;
        payload["warnings"] = diagnostics.Where(d => d.Severity != DiagnosticSeverity.Error).Select(d => d.Message).Distinct();
        payload["importer"] = importerVersion;
        payload["application_version"] = applicationVersion;
    }

    private static string ImporterVersion()
    {
        var version = typeof(global::ACadSharp.CadDocument).Assembly.GetName().Version;
        if (version is null) return "ACadSharp";
        var text = version.Build >= 0 ? version.ToString(3) : version.ToString();
        return $"ACadSharp {text}";
    }

    private sealed record MachiningPolicySummary(
        double LeaveSkinMm,
        bool PrioritizePartStability,
        bool LayeredCutting,
        bool AutomaticSafetyLayering,
        string CutOrder,
        IReadOnlyList<double> DepthPasses)
    {
        public static MachiningPolicySummary Create(ConversionConfig config) => new(
            config.Machining.LeaveSkin,
            config.Machining.PrioritizePartStability,
            config.Machining.LayeredCutting,
            NcGenerator.UsesAutomaticSafetyLayering(config),
            config.Machining.PrioritizePartStability ? "depth-major" : "path-major",
            NcGenerator.DepthPasses(config));
    }
}
