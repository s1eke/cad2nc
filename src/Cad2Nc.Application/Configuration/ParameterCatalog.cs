using System.Collections.Immutable;
using System.Globalization;
using Cad2Nc.Core;

namespace Cad2Nc.Application;

public enum ParameterSection { Root, Tool, Machining, Machine, Workpiece, Selection }

/// <summary>Metadata descriptor for a machining, machine, workpiece, or selection field.</summary>
public sealed record ParameterDescriptor(
    string Key,
    string Label,
    string Unit,
    string InspectionGroupId,
    ParameterSection Section,
    string? JsonPropertyName,
    bool IsSimpleCore,
    bool IsTaskLocal,
    Func<ConversionConfig, object>? ValueAccessor = null,
    string? InspectionLabel = null)
{
    public bool IsPortableConfig => ValueAccessor is not null;
    public string EffectiveInspectionLabel => InspectionLabel ?? Label;
}

/// <summary>Single source of truth for parameter metadata, JSON schemas, comparison formatting, and UI routing.</summary>
public static class ParameterCatalog
{
    public const string ReviewDrawingGroup = "review.drawing";
    public const string ReviewSelectionGroup = "review.selection";
    public const string ReviewToolGroup = "review.tool";
    public const string ReviewDepthGroup = "review.depth";
    public const string ReviewOriginGroup = "review.origin";
    public const string ReviewControllerGroup = "review.controller";

    private static readonly ImmutableArray<ParameterDescriptor> AllDescriptors =
    [
        // 30 portable configuration parameters (in canonical comparison display order)
        new(nameof(ToolConfig.ToolNumber), "刀号 T", "", ReviewToolGroup, ParameterSection.Tool, "toolNumber",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Tool.ToolNumber),
        new(nameof(ToolConfig.LengthOffset), "长度补偿 H", "", ReviewToolGroup, ParameterSection.Tool, "lengthOffset",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Tool.LengthOffset, InspectionLabel: "刀长补偿号 H"),
        new(nameof(ToolConfig.ToolType), "刀具名称", "", ReviewToolGroup, ParameterSection.Tool, "toolType",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Tool.ToolType),
        new(nameof(ToolConfig.Diameter), "刀具直径", " mm", ReviewToolGroup, ParameterSection.Tool, "diameter",
            IsSimpleCore: true, IsTaskLocal: false, c => c.Tool.Diameter),
        new(nameof(ToolConfig.SpindleDirection), "主轴方向", "", ReviewToolGroup, ParameterSection.Tool, "spindleDirection",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Tool.SpindleDirection),

        new(nameof(MachiningConfig.SpindleSpeed), "主轴转速", " rpm", ReviewToolGroup, ParameterSection.Machining, "spindleSpeed",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.SpindleSpeed),
        new(nameof(MachiningConfig.CuttingFeed), "切削进给", " mm/min", ReviewToolGroup, ParameterSection.Machining, "cuttingFeed",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.CuttingFeed),
        new(nameof(MachiningConfig.PlungeFeed), "下刀进给", " mm/min", ReviewToolGroup, ParameterSection.Machining, "plungeFeed",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.PlungeFeed),
        new(nameof(MachiningConfig.CuttingDepth), "加工深度 Z", " mm", ReviewDepthGroup, ParameterSection.Machining, "cuttingDepth",
            IsSimpleCore: true, IsTaskLocal: false, c => c.Machining.CuttingDepth, InspectionLabel: "加工深度"),
        new(nameof(MachiningConfig.SafeZ), "安全高度", " mm", ReviewDepthGroup, ParameterSection.Machining, "safeZ",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.SafeZ),
        new(nameof(MachiningConfig.MaxStepDown), "单层下切", " mm", ReviewDepthGroup, ParameterSection.Machining, "maxStepDown",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.MaxStepDown),
        new(nameof(MachiningConfig.LeaveSkin), "留皮厚度", " mm", ReviewDepthGroup, ParameterSection.Machining, "leaveSkin",
            IsSimpleCore: true, IsTaskLocal: false, c => c.Machining.LeaveSkin),
        new(nameof(MachiningConfig.LayeredCutting), "分层加工", "", ReviewDepthGroup, ParameterSection.Machining, "layeredCutting",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.LayeredCutting, InspectionLabel: "分层切割"),
        new(nameof(MachiningConfig.PrioritizePartStability), "优先保持零件稳定", "", ReviewDepthGroup, ParameterSection.Machining, "prioritizePartStability",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.PrioritizePartStability),
        new(nameof(MachiningConfig.EdgeAllowance), "封边吃料", " mm", ReviewToolGroup, ParameterSection.Machining, "edgeAllowance",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.EdgeAllowance),
        new(nameof(MachiningConfig.CutDirection), "走刀方向", "", ReviewToolGroup, ParameterSection.Machining, "cutDirection",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.CutDirection),

        new(nameof(MachineConfig.Profile), "机床配置", "", ReviewControllerGroup, ParameterSection.Machine, "profile",
            IsSimpleCore: true, IsTaskLocal: false, c => c.Machine.Profile),
        new(nameof(ConversionConfig.OriginMode), "XY 零点", "", ReviewOriginGroup, ParameterSection.Root, "originMode",
            IsSimpleCore: false, IsTaskLocal: false, c => c.OriginMode, InspectionLabel: "XY 原点方式"),

        new(nameof(MachiningConfig.BoardThickness), "板厚", " mm", ReviewDepthGroup, ParameterSection.Machining, "boardThickness",
            IsSimpleCore: true, IsTaskLocal: false, c => c.Machining.BoardThickness),
        new(nameof(MachiningConfig.ZReference), "Z 零点", "", ReviewDepthGroup, ParameterSection.Machining, "zReference",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.ZReference, InspectionLabel: "Z 零点基准"),
        new(nameof(MachiningConfig.EntryMode), "下刀方式", "", ReviewDepthGroup, ParameterSection.Machining, "entryMode",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.EntryMode),
        new(nameof(MachiningConfig.RampLength), "斜坡长度", " mm", ReviewDepthGroup, ParameterSection.Machining, "rampLength",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.RampLength),
        new(nameof(MachiningConfig.RampFeed), "斜坡进给", " mm/min", ReviewDepthGroup, ParameterSection.Machining, "rampFeed",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machining.RampFeed, InspectionLabel: "斜下刀进给"),

        new(nameof(MachineConfig.ToolChange), "换刀输出", "", ReviewControllerGroup, ParameterSection.Machine, "toolChange",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machine.ToolChange, InspectionLabel: "刀具调用方式"),
        new(nameof(MachineConfig.UseProgramEnvelope), "程序外框", "", ReviewControllerGroup, ParameterSection.Machine, "useProgramEnvelope",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machine.UseProgramEnvelope),
        new(nameof(MachineConfig.ParkAtEnd), "结束停车", "", ReviewControllerGroup, ParameterSection.Machine, "parkAtEnd",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machine.ParkAtEnd),
        new(nameof(MachineConfig.ParkX), "停车 X", " mm", ReviewControllerGroup, ParameterSection.Machine, "parkX",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machine.ParkX),
        new(nameof(MachineConfig.ParkY), "停车 Y", " mm", ReviewControllerGroup, ParameterSection.Machine, "parkY",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machine.ParkY),
        new(nameof(MachineConfig.ParkZ), "停车 Z", " mm", ReviewControllerGroup, ParameterSection.Machine, "parkZ",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machine.ParkZ),
        new(nameof(MachineConfig.EmitM17), "末尾 M17", "", ReviewControllerGroup, ParameterSection.Machine, "emitM17",
            IsSimpleCore: false, IsTaskLocal: false, c => c.Machine.EmitM17),

        // Task-local workpiece & selection fields
        new("Contours", "加工轮廓", "", ReviewSelectionGroup, ParameterSection.Selection, null,
            IsSimpleCore: false, IsTaskLocal: false),
        new("CutSide", "加工侧", "", ReviewSelectionGroup, ParameterSection.Selection, null,
            IsSimpleCore: false, IsTaskLocal: false),
        new(nameof(WorkpieceSetup.SheetContourId), "母板", "", ReviewOriginGroup, ParameterSection.Workpiece, "sheetContourId",
            IsSimpleCore: false, IsTaskLocal: true),
        new(nameof(WorkpieceSetup.ManualOrigin), "手动原点", "", ReviewOriginGroup, ParameterSection.Workpiece, "manualOrigin",
            IsSimpleCore: false, IsTaskLocal: true),
        new("ManualOriginX", "手动原点 X", " mm", ReviewOriginGroup, ParameterSection.Workpiece, null,
            IsSimpleCore: false, IsTaskLocal: true),
        new("ManualOriginY", "手动原点 Y", " mm", ReviewOriginGroup, ParameterSection.Workpiece, null,
            IsSimpleCore: false, IsTaskLocal: true)
    ];

    private static readonly ImmutableDictionary<string, ParameterDescriptor> ByKey =
        AllDescriptors.ToImmutableDictionary(d => d.Key, StringComparer.Ordinal);

    public static IReadOnlyList<ParameterDescriptor> All => AllDescriptors;

    public static ImmutableArray<ParameterDescriptor> PortableParameters { get; } =
        AllDescriptors.Where(d => d.IsPortableConfig).ToImmutableArray();

    public static ImmutableArray<string> ToolJsonFields { get; } =
        AllDescriptors.Where(d => d.Section == ParameterSection.Tool && d.JsonPropertyName is not null)
            .Select(d => d.JsonPropertyName!).ToImmutableArray();

    public static ImmutableArray<string> MachiningJsonFields { get; } =
        AllDescriptors.Where(d => d.Section == ParameterSection.Machining && d.JsonPropertyName is not null)
            .Select(d => d.JsonPropertyName!).ToImmutableArray();

    public static ImmutableArray<string> MachineJsonFields { get; } =
        AllDescriptors.Where(d => d.Section == ParameterSection.Machine && d.JsonPropertyName is not null)
            .Select(d => d.JsonPropertyName!).ToImmutableArray();

    public static bool TryGet(string? key, out ParameterDescriptor descriptor)
    {
        if (string.IsNullOrEmpty(key))
        {
            descriptor = null!;
            return false;
        }
        return ByKey.TryGetValue(key, out descriptor!);
    }

    public static string GetLabel(string? key, string fallback = "加工参数") =>
        TryGet(key, out var descriptor) ? descriptor.Label : fallback;

    public static string GetInspectionLabel(string? key, string fallback = "加工参数") =>
        TryGet(key, out var descriptor) ? descriptor.EffectiveInspectionLabel : fallback;

    public static string GetInspectionGroupId(string? relatedField) =>
        TryGet(relatedField, out var descriptor) ? descriptor.InspectionGroupId : ReviewOriginGroup;

    public static bool IsSimpleCoreField(string? key) =>
        TryGet(key, out var descriptor) && descriptor.IsSimpleCore;

    public static bool RequiresAdvancedRecoveryField(string? key) =>
        !string.IsNullOrWhiteSpace(key) &&
        !IsSimpleCoreField(key) &&
        !string.Equals(key, nameof(MachiningConfig.PrioritizePartStability), StringComparison.Ordinal);

    public static bool IsTaskLocalField(string? key) =>
        TryGet(key, out var descriptor) && descriptor.IsTaskLocal;

    public static string FormatValue(object value, string unit = "")
    {
        ArgumentNullException.ThrowIfNull(value);
        var formatted = value switch
        {
            SpindleDirection spindle => spindle == SpindleDirection.Clockwise ? "正转（M03）" : "反转（M04）",
            CutDirection cut => cut == CutDirection.Counterclockwise ? "逆时针" : "顺时针",
            MachineProfile profile => profile == MachineProfile.LncRouter ? "宝元 LNC · 当前木工开料机" : "通用 Fanuc · 旧版",
            ZReference reference => reference == ZReference.WorkpieceBottom ? "板底／垫板上表面" : "板材上表面",
            OriginMode origin => origin switch
            {
                OriginMode.SheetLowerLeft => "母板左下角",
                OriginMode.Manual => "手动 CAD 坐标",
                _ => "刀心包围框左下角"
            },
            EntryMode entry => entry == EntryMode.Ramp ? "沿轮廓斜向下刀" : "垂直下刀",
            ToolChangeMode change => change == ToolChangeMode.ToolOnly ? "单独 T 刀号" : "T + M06",
            bool enabled => enabled ? "开启" : "关闭",
            double number => number.ToString("G", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };
        return formatted + unit;
    }

    public static IReadOnlyList<ParameterComparison> Compare(ConversionConfig current, ConversionConfig candidate)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(candidate);
        var result = new List<ParameterComparison>(PortableParameters.Length);
        foreach (var descriptor in PortableParameters)
        {
            var before = descriptor.ValueAccessor!(current);
            var after = descriptor.ValueAccessor!(candidate);
            result.Add(new ParameterComparison(
                descriptor.Key,
                descriptor.Label,
                FormatValue(before, descriptor.Unit),
                FormatValue(after, descriptor.Unit),
                !Equals(before, after)));
        }
        return result.AsReadOnly();
    }
}
