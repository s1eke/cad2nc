using System.Text;
using System.Text.Json;
using Cad2Nc.Core;

namespace Cad2Nc.Application;

public sealed record ParameterComparison(string Key, string Label, string CurrentValue, string ImportedValue, bool IsChanged);

/// <summary>Portable parameter files and the versioned configuration reader shared by task files.</summary>
public static class ParameterConfigurationStorage
{
    public const string Extension = ".cad2nc.config.json";
    public const int SchemaVersion = 3;
    private const int MaximumBytes = 256 * 1024;

    private static readonly string[] RootConfigFields = ["tool", "machining", "machine", "originMode"];
    private static readonly string[] PortableFileFields = ["schemaVersion", "name", "tool", "machining", "machine", "originMode"];

    public static ParameterPreset Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (new FileInfo(path).Length > MaximumBytes) throw new InvalidDataException("参数配置文件超过 256 KB 上限。");
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("配置须为完整对象。");
            var versions = json.RootElement.EnumerateObject().Where(p => p.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (versions.Length != 1) throw new InvalidDataException("配置缺少或重复格式版本。");
            var version = StrictJsonReader.ReadInt32(versions[0].Value, "格式版本", trailingPeriod: true);
            if (version != SchemaVersion)
                throw new InvalidDataException($"参数配置格式为 v{version}，仅支持 v{SchemaVersion}。请用匹配的 CAD2NC 版本打开。");
            var root = StrictJsonReader.ReadObject(json.RootElement, "配置", PortableFileFields, trailingPeriod: true);
            var name = ValidateName(StrictJsonReader.ReadText(root["name"], "配置名称", trailingPeriod: true));
            var config = ReadCurrentConfigParts(root);
            config.Validate();
            return new ParameterPreset(name, config);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidDataException("参数配置文件无效：" + error.Message, error);
        }
    }

    public static string Save(string path, string name, ConversionConfig config)
    {
        name = ValidateName(name);
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        path = NormalizePath(path);
        // Explicitly enumerate portable fields: future session or task fields must never leak into this format.
        var file = new
        {
            schemaVersion = SchemaVersion,
            name,
            config.OriginMode,
            machine = new
            {
                config.Machine.Profile,
                config.Machine.ToolChange,
                config.Machine.UseProgramEnvelope,
                config.Machine.ParkAtEnd,
                config.Machine.ParkX,
                config.Machine.ParkY,
                config.Machine.ParkZ,
                config.Machine.EmitM17
            },
            tool = new
            {
                config.Tool.ToolNumber,
                config.Tool.LengthOffset,
                config.Tool.ToolType,
                config.Tool.Diameter,
                config.Tool.SpindleDirection
            },
            machining = new
            {
                config.Machining.SpindleSpeed,
                config.Machining.CuttingFeed,
                config.Machining.CuttingDepth,
                config.Machining.CutDirection,
                config.Machining.EdgeAllowance,
                config.Machining.SafeZ,
                config.Machining.PlungeFeed,
                config.Machining.MaxStepDown,
                config.Machining.BoardThickness,
                config.Machining.LeaveSkin,
                config.Machining.ZReference,
                config.Machining.LayeredCutting,
                config.Machining.PrioritizePartStability,
                config.Machining.EntryMode,
                config.Machining.RampLength,
                config.Machining.RampFeed
            }
        };
        var text = JsonSerializer.Serialize(file, TaskStorage.JsonOptions);
        if (Encoding.UTF8.GetByteCount(text) > MaximumBytes) throw new ArgumentException("参数配置文件超过 256 KB 上限。");
        return AtomicFile.WriteText(path, text, new UTF8Encoding(false));
    }

    public static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var rawName = SavePaths.RawLeafSegment(path);
        SavePaths.ValidateFileName(rawName, nameof(path));
        path = Path.GetFullPath(path);
        RequireName(path);
        if (path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            RequireName(path[..^Extension.Length]);
            return path;
        }
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) path = path[..^5];
        if (path.EndsWith(".config", StringComparison.OrdinalIgnoreCase)) path = path[..^7];
        if (path.EndsWith(".cad2nc", StringComparison.OrdinalIgnoreCase)) path = path[..^7];
        RequireName(path);
        return path + Extension;
    }

    public static IReadOnlyList<ParameterComparison> Compare(ConversionConfig current, ConversionConfig candidate)
        => ParameterCatalog.Compare(current, candidate);

    internal static string ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (name.Length is 0 or > 80) throw new ArgumentException("配置名称须为 1–80 个字符。");
        return name;
    }

    internal static ConversionConfig ReadCompleteConfig(JsonElement element)
    {
        var root = StrictJsonReader.ReadObject(element, "参数", RootConfigFields, trailingPeriod: true);
        var config = ReadCurrentConfigParts(root);
        config.Validate();
        return config;
    }

    private static ConversionConfig ReadCurrentConfigParts(IReadOnlyDictionary<string, JsonElement> root)
    {
        var tool = StrictJsonReader.ReadObject(root["tool"], "刀具", ParameterCatalog.ToolJsonFields, trailingPeriod: true);
        var machining = StrictJsonReader.ReadObject(root["machining"], "加工参数", ParameterCatalog.MachiningJsonFields, trailingPeriod: true);
        var machine = StrictJsonReader.ReadObject(root["machine"], "机床", ParameterCatalog.MachineJsonFields, trailingPeriod: true);

        return new ConversionConfig
        {
            Tool = new ToolConfig
            {
                ToolNumber = StrictJsonReader.ReadInt32(tool["toolNumber"], "刀号 T", trailingPeriod: true),
                LengthOffset = StrictJsonReader.ReadInt32(tool["lengthOffset"], "长度补偿 H", trailingPeriod: true),
                ToolType = StrictJsonReader.ReadText(tool["toolType"], "刀具名称", trailingPeriod: true),
                Diameter = StrictJsonReader.ReadFiniteDouble(tool["diameter"], "刀具直径", trailingPeriod: true),
                SpindleDirection = StrictJsonReader.ReadEnum<SpindleDirection>(tool["spindleDirection"], "主轴方向", trailingPeriod: true)
            },
            Machining = new MachiningConfig
            {
                SpindleSpeed = StrictJsonReader.ReadInt32(machining["spindleSpeed"], "主轴转速", trailingPeriod: true),
                CuttingFeed = StrictJsonReader.ReadFiniteDouble(machining["cuttingFeed"], "切削进给", trailingPeriod: true),
                CuttingDepth = StrictJsonReader.ReadFiniteDouble(machining["cuttingDepth"], "加工深度", trailingPeriod: true),
                CutDirection = StrictJsonReader.ReadEnum<CutDirection>(machining["cutDirection"], "走刀方向", trailingPeriod: true),
                EdgeAllowance = StrictJsonReader.ReadFiniteDouble(machining["edgeAllowance"], "封边吃料", trailingPeriod: true),
                SafeZ = StrictJsonReader.ReadFiniteDouble(machining["safeZ"], "安全高度", trailingPeriod: true),
                PlungeFeed = StrictJsonReader.ReadFiniteDouble(machining["plungeFeed"], "下刀进给", trailingPeriod: true),
                MaxStepDown = StrictJsonReader.ReadFiniteDouble(machining["maxStepDown"], "单层下切", trailingPeriod: true),
                LeaveSkin = StrictJsonReader.ReadFiniteDouble(machining["leaveSkin"], "留皮厚度", trailingPeriod: true),
                BoardThickness = StrictJsonReader.ReadFiniteDouble(machining["boardThickness"], "板厚", trailingPeriod: true),
                ZReference = StrictJsonReader.ReadEnum<ZReference>(machining["zReference"], "Z 零点", trailingPeriod: true),
                LayeredCutting = StrictJsonReader.ReadBoolean(machining["layeredCutting"], "分层加工", trailingPeriod: true),
                PrioritizePartStability = StrictJsonReader.ReadBoolean(machining["prioritizePartStability"], "优先保持零件稳定", trailingPeriod: true),
                EntryMode = StrictJsonReader.ReadEnum<EntryMode>(machining["entryMode"], "下刀方式", trailingPeriod: true),
                RampLength = StrictJsonReader.ReadFiniteDouble(machining["rampLength"], "斜坡长度", trailingPeriod: true),
                RampFeed = StrictJsonReader.ReadFiniteDouble(machining["rampFeed"], "斜坡进给", trailingPeriod: true)
            },
            OriginMode = StrictJsonReader.ReadEnum<OriginMode>(root["originMode"], "XY 零点", trailingPeriod: true),
            Machine = new MachineConfig
            {
                Profile = StrictJsonReader.ReadEnum<MachineProfile>(machine["profile"], "机床配置", trailingPeriod: true),
                ToolChange = StrictJsonReader.ReadEnum<ToolChangeMode>(machine["toolChange"], "换刀输出", trailingPeriod: true),
                UseProgramEnvelope = StrictJsonReader.ReadBoolean(machine["useProgramEnvelope"], "程序外框", trailingPeriod: true),
                ParkAtEnd = StrictJsonReader.ReadBoolean(machine["parkAtEnd"], "结束停车", trailingPeriod: true),
                ParkX = StrictJsonReader.ReadFiniteDouble(machine["parkX"], "停车 X", trailingPeriod: true),
                ParkY = StrictJsonReader.ReadFiniteDouble(machine["parkY"], "停车 Y", trailingPeriod: true),
                ParkZ = StrictJsonReader.ReadFiniteDouble(machine["parkZ"], "停车 Z", trailingPeriod: true),
                EmitM17 = StrictJsonReader.ReadBoolean(machine["emitM17"], "末尾 M17", trailingPeriod: true)
            }
        };
    }

    private static void RequireName(string path)
    {
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("配置文件名不能为空。", nameof(path));
        SavePaths.ValidateFileName(fileName, nameof(path));
    }
}
