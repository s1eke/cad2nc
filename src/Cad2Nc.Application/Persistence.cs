using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cad2Nc.Core;

namespace Cad2Nc.Application;

public sealed record ViewState
{
    public double CenterX { get; init; }
    public double CenterY { get; init; }
    public double Scale { get; init; } = 1;
    public bool HasViewport { get; init; }
    public bool ShowSource { get; init; } = true;
    public bool ShowFinished { get; init; } = true;
    public bool ShowToolpaths { get; init; } = true;
    public bool ShowRapid { get; init; } = true;
    public bool ShowDirections { get; init; } = true;
    public bool LeftPanelOpen { get; init; } = true;
    public bool RightPanelOpen { get; init; } = true;
    public bool InspectionPanelOpen { get; init; } = true;
    public double LeftWidth { get; init; } = 240;
    public double RightWidth { get; init; } = 320;
    public double ResultHeightRatio { get; init; } = 0.23;
    public string ActiveInspector { get; init; } = "Contours";
    public string Theme { get; init; } = "Default";
    public ViewState Sanitize() => this with
    {
        CenterX = double.IsFinite(CenterX) ? CenterX : 0,
        CenterY = double.IsFinite(CenterY) ? CenterY : 0,
        Scale = double.IsFinite(Scale) && Scale > 0 ? Math.Clamp(Scale, 1e-7, 1e7) : 1,
        LeftWidth = double.IsFinite(LeftWidth) ? Math.Clamp(LeftWidth, 240, 400) : 240,
        RightWidth = double.IsFinite(RightWidth) ? Math.Clamp(RightWidth, 320, 480) : 320,
        ResultHeightRatio = double.IsFinite(ResultHeightRatio) ? Math.Clamp(ResultHeightRatio, 0.22, 0.55) : 0.23,
        ActiveInspector = ActiveInspector is "Contours" or "Parameters" ? ActiveInspector : "Contours",
        Theme = Theme is "Light" or "Dark" ? Theme : "Default"
    };
}

public sealed record ParameterPreset(string Name, ConversionConfig Config, bool IsBuiltIn = false);
public sealed record SavedContour(string Id, string Fingerprint, bool Included, CutSide Side);
public sealed record TaskFile(int SchemaVersion, string SourcePath, string SourceHash,
    ConversionConfig Config, ImmutableArray<SavedContour> Contours, ViewState View, WorkpieceSetup Workpiece);

public sealed class SourceFileMissingException(string sourcePath) : IOException($"找不到任务引用的图纸：{sourcePath}")
{
    public string SourcePath { get; } = sourcePath;
}

public static class TaskStorage
{
    public const int SchemaVersion = 3;
    private static readonly string[] V3TaskFields =
        ["schemaVersion", "sourcePath", "sourceHash", "config", "contours", "view", "workpiece"];
    private static readonly string[] V3ViewFields =
    [
        "centerX", "centerY", "scale", "hasViewport", "showSource", "showFinished", "showToolpaths",
        "showRapid", "showDirections", "leftPanelOpen", "rightPanelOpen", "inspectionPanelOpen", "leftWidth",
        "rightWidth", "resultHeightRatio", "activeInspector", "theme"
    ];
    private static readonly string[] V3ContourFields = ["id", "fingerprint", "included", "side"];
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static TaskFile Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("任务文件超过 4 MB 上限");
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var properties = StrictJsonReader.ReadObject(json.RootElement, "任务");
            if (!properties.TryGetValue("schemaVersion", out var schemaElement))
                throw new InvalidDataException("任务缺少必填字段：schemaVersion");
            var version = StrictJsonReader.ReadInt32(schemaElement, "格式版本");
            if (version != SchemaVersion) throw new InvalidDataException($"任务格式为 v{version}，仅支持 v{SchemaVersion}。请用匹配的 CAD2NC 版本打开。");
            StrictJsonReader.ValidateKnownProperties(properties, V3TaskFields, "任务");
            StrictJsonReader.RequireProperties(properties, V3TaskFields, "任务");

            var sourcePath = StrictJsonReader.ReadText(properties["sourcePath"], "任务 sourcePath");
            var sourceHash = StrictJsonReader.ReadText(properties["sourceHash"], "任务 sourceHash");
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(sourceHash))
                throw new InvalidDataException("任务文件内容不完整");

            // Version three is a closed format. Validate and construct every nested object
            // directly once without duplicate deserialization or duplicate validation.
            var view = ReadCompleteView(properties["view"]);
            var contours = ReadCompleteContours(properties["contours"]);
            var workpiece = ReadCompleteWorkpiece(properties["workpiece"]);
            var config = ParameterConfigurationStorage.ReadCompleteConfig(properties["config"]);
            if (config.OriginMode == OriginMode.Manual && workpiece.ManualOrigin is null)
                throw new InvalidDataException("手动原点模式必须完整指定 X、Y 坐标");
            return new TaskFile(version, sourcePath, sourceHash, config, contours, view.Sanitize(), workpiece);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidDataException("任务文件无效：" + error.Message, error);
        }
    }

    private static ViewState ReadCompleteView(JsonElement element)
    {
        var properties = StrictJsonReader.ReadObject(element, "任务视图", V3ViewFields);
        return new ViewState
        {
            CenterX = StrictJsonReader.ReadFiniteDouble(properties["centerX"], "任务视图 centerX"),
            CenterY = StrictJsonReader.ReadFiniteDouble(properties["centerY"], "任务视图 centerY"),
            Scale = StrictJsonReader.ReadFiniteDouble(properties["scale"], "任务视图 scale"),
            HasViewport = StrictJsonReader.ReadBoolean(properties["hasViewport"], "任务视图 hasViewport"),
            ShowSource = StrictJsonReader.ReadBoolean(properties["showSource"], "任务视图 showSource"),
            ShowFinished = StrictJsonReader.ReadBoolean(properties["showFinished"], "任务视图 showFinished"),
            ShowToolpaths = StrictJsonReader.ReadBoolean(properties["showToolpaths"], "任务视图 showToolpaths"),
            ShowRapid = StrictJsonReader.ReadBoolean(properties["showRapid"], "任务视图 showRapid"),
            ShowDirections = StrictJsonReader.ReadBoolean(properties["showDirections"], "任务视图 showDirections"),
            LeftPanelOpen = StrictJsonReader.ReadBoolean(properties["leftPanelOpen"], "任务视图 leftPanelOpen"),
            RightPanelOpen = StrictJsonReader.ReadBoolean(properties["rightPanelOpen"], "任务视图 rightPanelOpen"),
            InspectionPanelOpen = StrictJsonReader.ReadBoolean(properties["inspectionPanelOpen"], "任务视图 inspectionPanelOpen"),
            LeftWidth = StrictJsonReader.ReadFiniteDouble(properties["leftWidth"], "任务视图 leftWidth"),
            RightWidth = StrictJsonReader.ReadFiniteDouble(properties["rightWidth"], "任务视图 rightWidth"),
            ResultHeightRatio = StrictJsonReader.ReadFiniteDouble(properties["resultHeightRatio"], "任务视图 resultHeightRatio"),
            ActiveInspector = StrictJsonReader.ReadText(properties["activeInspector"], "任务视图 activeInspector"),
            Theme = StrictJsonReader.ReadText(properties["theme"], "任务视图 theme")
        };
    }

    private static ImmutableArray<SavedContour> ReadCompleteContours(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array) throw new InvalidDataException("任务轮廓须为数组");
        var contours = ImmutableArray.CreateBuilder<SavedContour>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in element.EnumerateArray())
        {
            if (contours.Count >= 2500) throw new InvalidDataException("任务轮廓数量超过 2500 条上限");
            var properties = StrictJsonReader.ReadObject(item, "任务轮廓", V3ContourFields);
            var id = StrictJsonReader.ReadText(properties["id"], "任务轮廓 id");
            var fingerprint = StrictJsonReader.ReadText(properties["fingerprint"], "任务轮廓 fingerprint");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(fingerprint) || !seenIds.Add(id))
                throw new InvalidDataException("任务轮廓记录无效");
            var included = StrictJsonReader.ReadBoolean(properties["included"], "任务轮廓 included");
            var side = StrictJsonReader.ReadEnum<CutSide>(properties["side"], "任务轮廓 side");
            contours.Add(new SavedContour(id, fingerprint, included, side));
        }
        return contours.ToImmutable();
    }

    private static WorkpieceSetup ReadCompleteWorkpiece(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("工件原点设置须为完整对象");
        var properties = StrictJsonReader.ReadObject(element, "工件原点设置");
        if (properties.Count != 2 || !properties.TryGetValue("sheetContourId", out var sheetContourId) ||
            !properties.TryGetValue("manualOrigin", out var manual))
            throw new InvalidDataException("工件原点设置缺少字段或包含未知字段");
        if (sheetContourId.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
            throw new InvalidDataException("母板轮廓编号须为文字或 null");
        Point2? manualOrigin = null;
        if (manual.ValueKind != JsonValueKind.Null)
        {
            if (manual.ValueKind != JsonValueKind.Object) throw new InvalidDataException("手动原点须为完整坐标");
            var coordinates = StrictJsonReader.ReadObject(manual, "手动原点");
            if (coordinates.Count != 2 ||
                !coordinates.TryGetValue("x", out var xElement) ||
                !coordinates.TryGetValue("y", out var yElement))
                throw new InvalidDataException("手动原点必须完整指定有限的 X、Y");
            manualOrigin = new Point2(
                StrictJsonReader.ReadFiniteDouble(xElement, "手动原点 X"),
                StrictJsonReader.ReadFiniteDouble(yElement, "手动原点 Y"));
        }
        return new WorkpieceSetup
        {
            SheetContourId = sheetContourId.ValueKind == JsonValueKind.Null ? null : sheetContourId.GetString(),
            ManualOrigin = manualOrigin
        };
    }

    public static string ResolveSource(string taskPath, TaskFile task)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskPath);
        ArgumentNullException.ThrowIfNull(task);
        if (string.IsNullOrWhiteSpace(task.SourcePath))
            throw new InvalidDataException("任务缺少有效的图纸路径");
        if (IsUncOrDevicePath(task.SourcePath))
            throw new InvalidDataException("不支持从远程 UNC 共享或设备路径自动打开图纸");
        var fullTaskPath = Path.GetFullPath(taskPath);
        var taskDirectory = Path.GetDirectoryName(fullTaskPath);
        if (string.IsNullOrEmpty(taskDirectory))
            throw new ArgumentException("任务路径须包含有效目录与文件名。", nameof(taskPath));
        string resolved;
        try
        {
            resolved = Path.GetFullPath(task.SourcePath, taskDirectory);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("任务引用的图纸路径无效：" + error.Message, error);
        }
        if (IsUncOrDevicePath(resolved))
            throw new InvalidDataException("不支持从远程 UNC 共享或设备路径自动打开图纸");
        var extension = Path.GetExtension(resolved);
        if (!extension.Equals(".dwg", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".dxf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("任务引用的图纸须为 DWG 或 DXF 文件");
        return resolved;
    }

    private static bool IsUncOrDevicePath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ||
        path.StartsWith("//", StringComparison.Ordinal) ||
        (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsUnc);

    public static void Save(string path, CadDocument document, ConversionConfig config,
        ImmutableDictionary<string, ContourSelection> selection, ViewState view, WorkpieceSetup? workpiece = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(view);
        config.Validate();
        if (config.OriginMode == OriginMode.Manual && workpiece?.ManualOrigin is null)
            throw new ArgumentException("手动原点模式必须完整指定 X、Y 坐标", nameof(workpiece));
        if (workpiece?.ManualOrigin is { } origin && (!double.IsFinite(origin.X) || !double.IsFinite(origin.Y)))
            throw new ArgumentException("手动原点须为有限坐标", nameof(workpiece));
        if (!path.EndsWith(".cad2nc.json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("任务文件须使用 .cad2nc.json 扩展名");
        var fullPath = Path.GetFullPath(path);
        var taskDirectory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(taskDirectory))
            throw new ArgumentException("任务路径须包含有效目录与文件名。", nameof(path));
        if (fullPath.Equals(Path.GetFullPath(document.SourcePath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("任务文件不能覆盖源 CAD");
        var relative = Path.GetRelativePath(taskDirectory, document.SourcePath);
        var contours = ImmutableArray.CreateBuilder<SavedContour>(document.Contours.Length);
        foreach (var contour in document.Contours)
        {
            if (!selection.TryGetValue(contour.Id, out var choice))
                throw new ArgumentException($"缺少轮廓 {contour.Id} 的加工选择", nameof(selection));
            contours.Add(new SavedContour(contour.Id, contour.Fingerprint, choice.Included, choice.Side));
        }
        var file = new TaskFile(SchemaVersion, relative, document.SourceHash, config,
            contours.MoveToImmutable(), view.Sanitize(), workpiece ?? new());
        AtomicFile.WriteText(fullPath, JsonSerializer.Serialize(file, JsonOptions), new UTF8Encoding(false));
    }
}

public sealed class UserStore
{
    public const string DefaultPresetName = "默认配置";
    public static ParameterPreset DefaultPreset { get; } = new(DefaultPresetName, ConfigurationDefaults.Lnc(), IsBuiltIn: true);
    private readonly string directory;
    private readonly string defaultTaskDirectory;
    private readonly string defaultNcDirectory;
    private double ncReviewWidth = 480;
    private readonly ObservableCollection<ParameterPreset> presets = [DefaultPreset];
    public ReadOnlyObservableCollection<ParameterPreset> Presets { get; }
    public ObservableCollection<string> RecentTasks { get; } = [];
    public ConversionConfig LastConfig { get; set; } = new();
    public ConversionConfig StartupConfig { get; private set; } = ConfigurationDefaults.Lnc();
    public ViewState LastView { get; set; } = new();
    // The read-only NC inspector has a local preference independent of CAD/task layout.
    public double NcReviewWidth
    {
        get => ncReviewWidth;
        set => ncReviewWidth = double.IsFinite(value) ? Math.Clamp(value, 360, 800) : 480;
    }
    public string Theme { get; set; } = "Default";
    public bool AdvancedMode { get; set; }
    public string? TaskDirectoryOverride { get; private set; }
    public string? NcDirectoryOverride { get; private set; }
    public string TaskDirectory => TaskDirectoryOverride ?? defaultTaskDirectory;
    public string NcDirectory => NcDirectoryOverride ?? defaultNcDirectory;
    public string? LoadWarning { get; private set; }
    private string SettingsPath => Path.Combine(directory, "settings.json");

    public UserStore(string? directory = null)
    {
        Presets = new(presets);
        this.directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CAD2NC");
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(documents)) documents = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
        defaultTaskDirectory = Path.Combine(documents, "CAD2NC", "任务");
        defaultNcDirectory = Path.Combine(documents, "CAD2NC", "NC");
        if (File.Exists(SettingsPath))
        {
            try
            {
                if (new FileInfo(SettingsPath).Length > 4 * 1024 * 1024) throw new InvalidDataException();
                using var json = JsonDocument.Parse(File.ReadAllText(SettingsPath));
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    ReadSetting<int>(root, "schemaVersion") != SettingsMigrator.CurrentSettingsSchemaVersion)
                    throw new InvalidDataException();

                if (StrictJsonReader.TryGetPropertyCaseInsensitive(root, "lastConfig", out var savedConfigElement))
                {
                    try
                    {
                        LastConfig = SettingsMigrator.ReadOrMigrateConfig(savedConfigElement, out var migrated);
                        if (migrated)
                            LoadWarning ??= "上次使用的旧版参数已自动迁移至当前格式；其他有效配置和最近记录已保留。";
                    }
                    catch (Exception e) when (e is JsonException or ArgumentException or InvalidDataException)
                    { LoadWarning ??= "上次使用的参数无效，已恢复默认参数；其他有效配置和最近记录已保留。"; }
                }

                if (StrictJsonReader.TryGetPropertyCaseInsensitive(root, "startupConfig", out var startupElement))
                {
                    try
                    {
                        StartupConfig = SettingsMigrator.ReadOrMigrateConfig(startupElement, out var migrated);
                        if (migrated)
                            LoadWarning ??= "旧版启动默认参数已自动迁移至当前格式；其他设置保留。";
                    }
                    catch (Exception e) when (e is JsonException or ArgumentException or InvalidDataException)
                    { LoadWarning ??= "启动默认参数无效，已恢复宝元内置值；其他设置保留。"; }
                }

                LastView = (ReadSetting<ViewState>(root, "lastView") ?? new()).Sanitize();
                NcReviewWidth = ReadSetting<double?>(root, "ncReviewWidth") ?? 480;
                Theme = (LastView with { Theme = ReadSetting<string>(root, "theme") ?? "Default" }).Sanitize().Theme;
                AdvancedMode = ReadSetting<bool?>(root, "advancedMode") ?? false;

                if (StrictJsonReader.TryGetPropertyCaseInsensitive(root, "presets", out var savedPresets) &&
                    savedPresets.ValueKind == JsonValueKind.Array)
                {
                    var validPresets = new List<ParameterPreset>();
                    foreach (var item in savedPresets.EnumerateArray().Take(100))
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            LoadWarning ??= "部分已保存配置无效，其他有效配置和最近记录已保留。";
                            continue;
                        }
                        ParameterPreset? preset;
                        try
                        {
                            preset = item.Deserialize<ParameterPreset>(TaskStorage.JsonOptions);
                            if (preset is not null && StrictJsonReader.TryGetPropertyCaseInsensitive(item, "config", out var presetConfig))
                            {
                                var parsedConfig = SettingsMigrator.ReadOrMigrateConfig(presetConfig, out var migrated);
                                if (migrated)
                                    LoadWarning ??= "部分旧版预设已自动迁移至当前格式；其他有效配置和最近记录已保留。";
                                preset = preset with { Config = parsedConfig };
                            }
                            else
                            {
                                preset = null;
                            }
                        }
                        catch (Exception e) when (e is JsonException or ArgumentException or InvalidDataException)
                        { LoadWarning ??= "部分已保存配置无效，其他有效配置和最近记录已保留。"; continue; }

                        if (preset is null || string.IsNullOrWhiteSpace(preset.Name) || preset.Name.Trim().Length > 80 ||
                            preset.Config is null || preset.Config.GetValidationErrors().Count != 0)
                        { LoadWarning ??= "部分已保存配置无效，其他有效配置和最近记录已保留。"; continue; }
                        validPresets.Add(preset);
                    }
                    foreach (var preset in validPresets)
                    {
                        var name = preset.Name.Trim();
                        if (name.Equals(DefaultPresetName, StringComparison.OrdinalIgnoreCase))
                        { LoadWarning ??= "已保存配置名称无效，已跳过。"; continue; }
                        if (!presets.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                            presets.Add(new(name, preset.Config));
                    }
                }

                if (StrictJsonReader.TryGetPropertyCaseInsensitive(root, "recentTasks", out var recentTasks) &&
                    recentTasks.ValueKind == JsonValueKind.Array)
                {
                    foreach (var recent in recentTasks.EnumerateArray()
                        .Where(p => p.ValueKind == JsonValueKind.String)
                        .Select(p => p.GetString()!)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(12))
                    {
                        RecentTasks.Add(recent);
                    }
                }

                TaskDirectoryOverride = ReadDirectoryOverride(ReadSetting<string>(root, "taskDirectory"));
                NcDirectoryOverride = ReadDirectoryOverride(ReadSetting<string>(root, "ncDirectory"));
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
            {
                LoadWarning = "上次设置无法读取，已恢复默认参数；原设置文件保留。";
                LastConfig = new();
                StartupConfig = ConfigurationDefaults.Lnc();
                LastView = new();
                NcReviewWidth = 480;
                Theme = "Default";
                AdvancedMode = false;
                TaskDirectoryOverride = null;
                NcDirectoryOverride = null;
                presets.Clear();
                presets.Add(DefaultPreset);
                RecentTasks.Clear();
                return;
            }
        }
    }

    public void TouchRecent(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        var existing = RecentTasks.FirstOrDefault(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) RecentTasks.Remove(existing);
        RecentTasks.Insert(0, path);
        while (RecentTasks.Count > 12) RecentTasks.RemoveAt(RecentTasks.Count - 1);
    }

    public void SavePreset(string name, ConversionConfig config)
    {
        name = ParameterConfigurationStorage.ValidateName(name);
        RejectDefaultName(name);
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        var previous = presets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var replacement = new ParameterPreset(name, config);
        var candidate = presets.Where(p => !p.IsBuiltIn).Select(p => p == previous ? replacement : p).ToList();
        if (previous is null) candidate.Add(replacement);
        if (candidate.Count > 100) throw new InvalidOperationException("最多保存 100 个我的配置。");
        SaveSettings(TaskDirectoryOverride, NcDirectoryOverride, candidate);
        if (previous is not null) presets[presets.IndexOf(previous)] = replacement;
        else presets.Add(replacement);
    }

    public void RemovePreset(string name)
    {
        name = ParameterConfigurationStorage.ValidateName(name);
        RejectDefaultName(name);
        var preset = presets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (preset is null) return;
        var candidate = presets.Where(p => !p.IsBuiltIn && p != preset).ToArray();
        SaveSettings(TaskDirectoryOverride, NcDirectoryOverride, candidate);
        presets.Remove(preset);
    }

    public void Save()
        => SaveSettings(TaskDirectoryOverride, NcDirectoryOverride);

    public void SaveStartupConfig(ConversionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        SaveSettings(TaskDirectoryOverride, NcDirectoryOverride, startupConfig: config);
        StartupConfig = config;
    }

    public void UpdateTaskDirectory(string? directory)
    {
        var candidate = SavePaths.NormalizeDirectory(directory);
        SaveSettings(candidate, NcDirectoryOverride);
        TaskDirectoryOverride = candidate;
    }

    public void UpdateNcDirectory(string? directory)
    {
        var candidate = SavePaths.NormalizeDirectory(directory);
        SaveSettings(TaskDirectoryOverride, candidate);
        NcDirectoryOverride = candidate;
    }

    private void SaveSettings(string? taskDirectory, string? ncDirectory, IReadOnlyCollection<ParameterPreset>? candidatePresets = null, ConversionConfig? startupConfig = null)
    {
        var config = LastConfig is not null && LastConfig.GetValidationErrors().Count == 0 ? LastConfig : ConfigurationDefaults.Lnc();
        var view = (LastView ?? new ViewState()).Sanitize();
        var data = new SettingsData(SettingsMigrator.CurrentSettingsSchemaVersion, config, view, Theme,
            (candidatePresets ?? presets.Where(p => !p.IsBuiltIn).ToArray()).ToArray(), RecentTasks.ToArray(),
            taskDirectory, ncDirectory, NcReviewWidth, startupConfig ?? StartupConfig, AdvancedMode);
        AtomicFile.WriteText(SettingsPath, JsonSerializer.Serialize(data, TaskStorage.JsonOptions), new UTF8Encoding(false));
    }

    private static void RejectDefaultName(string name)
    {
        if (name.Equals(DefaultPresetName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("默认配置不能覆盖或删除，请另存为我的配置。");
    }

    private T? ReadSetting<T>(JsonElement root, string name)
    {
        if (!StrictJsonReader.TryGetPropertyCaseInsensitive(root, name, out var element) || element.ValueKind == JsonValueKind.Null) return default;
        try { return element.Deserialize<T>(TaskStorage.JsonOptions); }
        catch (JsonException) { LoadWarning ??= "部分上次设置无效，其他有效配置和最近记录已保留。"; return default; }
    }

    private string? ReadDirectoryOverride(string? path)
    {
        try { return SavePaths.NormalizeDirectory(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            LoadWarning ??= "上次保存目录无效，已恢复默认目录。";
            return null;
        }
    }

    private sealed record SettingsData(int SchemaVersion, ConversionConfig LastConfig, ViewState LastView,
        string Theme, ParameterPreset[] Presets, string[] RecentTasks, string? TaskDirectory = null, string? NcDirectory = null,
        double NcReviewWidth = 480, ConversionConfig? StartupConfig = null, bool AdvancedMode = false);
}
