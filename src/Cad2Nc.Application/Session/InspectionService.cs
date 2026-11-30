using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Cad2Nc.Core;

namespace Cad2Nc.Application;

/// <summary>Read-only snapshot passed to <see cref="InspectionService"/> to generate inspection &amp; guidance cards.</summary>
public sealed record InspectionContext(
    CadDocument? Document,
    NcDocument? NcDocument,
    string FileName,
    ConversionConfig Config,
    IReadOnlyList<ContourRow> Contours,
    IReadOnlyDictionary<string, string> ValidationErrors,
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyList<Diagnostic> TaskDiagnostics,
    ToolpathPlan? Plan,
    bool HasGeneratedNc,
    BatchNcGenerationResult? BatchResult,
    bool BatchResultCurrent,
    BatchNcProgram? SelectedBatchProgram,
    bool HasStalePlan,
    bool IsBusy,
    string? PlaybackError,
    long GenerationId);

/// <summary>Stateless builder for inspection, diagnostic, and operator guidance cards.</summary>
public static class InspectionService
{
    public static IReadOnlyList<InspectionItem> BuildItems(InspectionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var items = new List<InspectionItem>();
        var document = context.Document;

        if (context.NcDocument is { } ncDoc)
        {
            Automatic("auto.nc_document", "外部 NC 程序", $"{context.FileName} · {ncDoc.Lines.Count} 行（只读查看）",
                "当前以只读模式查看外部 NC 程序，不会修改原文件，也不会将程序参数覆盖软件加工配置。",
                InspectionStatus.Passed, InspectionScope.Document);
            if (context.PlaybackError is { } ncPlaybackError)
                Automatic("auto.playback", "刀路播放", "当前加工程序无法播放预览", ncPlaybackError,
                    InspectionStatus.Information, InspectionScope.Document);
            else if (ncDoc.Program is { } program)
                Automatic("auto.playback", "刀路播放",
                    $"已解析 {program.Motions.Length} 个运动块 · 预计移动 {program.DurationSeconds / 60:0.##} min",
                    "二维轨迹预览仅展示编程坐标，不包含机床偏置、实际刀具或夹具状态。",
                    InspectionStatus.Passed, InspectionScope.Document);
            for (var noticeIndex = 0; noticeIndex < ncDoc.Notices.Count; noticeIndex++)
            {
                var notice = ncDoc.Notices[noticeIndex];
                var summary = notice.LineIndex is { } line ? $"第 {line + 1} 行：{notice.Message}" : notice.Message;
                Automatic($"nc.notice.{noticeIndex + 1}", "NC 解析提示", summary,
                    "该提示来自外部 NC 只读解析器，请结合程序原文核对。",
                    InspectionStatus.Information, InspectionScope.Document);
            }
            return items;
        }

        var contours = context.Contours;
        var config = context.Config;
        var errors = context.ValidationErrors;
        var ready = document is not null && !context.HasStalePlan && !context.IsBusy &&
            !context.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) &&
            ((context.Plan is not null && context.HasGeneratedNc) || (context.BatchResultCurrent && context.BatchResult?.Succeeded == true));

        var selected = contours.Where(c => c.IsIncluded).ToArray();
        var lncProfile = config.Machine.Profile == MachineProfile.LncRouter;
        var compensationDescription = lncProfile
            ? "软件已计算刀径补偿；宝元 LNC 现场格式不输出 G40，不能再叠加 G41/G42。"
            : "软件已计算刀径补偿并输出 G40，不能再叠加 G41/G42。";
        var controllerModes = lncProfile
            ? "毫米、XY 平面、绝对坐标、每分钟进给、G54、G43 H（宝元 LNC 现场格式不输出 G40）。"
            : "毫米、XY 平面、绝对坐标、每分钟进给、G54、G40、G43 H。";
        var drawingBounds = contours.Count == 0
            ? default
            : new Bounds2(
                contours.Min(c => c.Contour.Bounds.MinX),
                contours.Min(c => c.Contour.Bounds.MinY),
                contours.Max(c => c.Contour.Bounds.MaxX),
                contours.Max(c => c.Contour.Bounds.MaxY));

        string depthResult;
        if (errors.Count == 0)
        {
            try
            {
                depthResult = $"板面 Z {config.SurfaceZ:0.###} mm，切入 {config.SurfaceZ - config.Machining.CuttingDepth:0.###} mm，共 {NcGenerator.DepthPasses(config).Count} 遍。";
            }
            catch (ArgumentException ex)
            {
                depthResult = ex.Message;
            }
        }
        else
        {
            depthResult = "参数修正后显示加工遍数。";
        }

        Automatic("auto.document", "图纸读取",
            document is null ? "先打开要加工的图纸" : $"已识别 {contours.Count} 个闭合轮廓",
            "软件根据图纸中的闭合边线识别轮廓。图纸内容是否完整仍需对照原图核对。",
            document is null ? InspectionStatus.Pending : InspectionStatus.Passed, InspectionScope.Document);

        Automatic("auto.selection", "加工范围",
            selected.Length == 0 ? "尚未选择加工轮廓" : $"已选择 {selected.Length} 个轮廓",
            "在工作台勾选要加工的轮廓，并分别选择加工外边还是内孔。",
            document is null ? InspectionStatus.Pending : selected.Length == 0 ? InspectionStatus.Blocked : InspectionStatus.Passed,
            parameterKey: "Contours", ids: selected.Select(c => c.Id).ToImmutableArray());

        Automatic("auto.parameters", "参数格式与范围",
            errors.Count == 0 ? "参数数值符合软件要求" : $"有 {errors.Count} 项参数需要修改",
            errors.Count == 0
                ? "通过数值校验不代表参数适合实际材料、刀具或机床，请按现场工艺核对。"
                : string.Join("\n", errors.Select(e => $"{ParameterCatalog.GetInspectionLabel(e.Key)}：{e.Value}")),
            errors.Count == 0 ? InspectionStatus.Passed : InspectionStatus.Blocked,
            parameterKey: errors.Keys.FirstOrDefault());

        Automatic("auto.plan", "刀路与加工程序",
            ready ? "当前参数的完整加工程序已生成" : context.HasStalePlan ? "参数已修改，请重新生成刀路" : "生成刀路后检查加工程序",
            "软件检查轮廓关系、刀具间隙和刀路完整性；任何选中轮廓无法加工时都不会输出部分程序。",
            ready ? InspectionStatus.Passed
                : context.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ? InspectionStatus.Blocked
                : InspectionStatus.Pending);

        if (context.PlaybackError is { } playbackError)
            Automatic("auto.playback", "刀路播放", "当前加工程序无法播放预览", playbackError, InspectionStatus.Information);

        Guidance("review.drawing", "图纸与尺寸",
            document is null
                ? "打开图纸后核对"
                : $"{context.FileName} · {contours.Count} 个闭合轮廓 · 单位 mm\n识别轮廓整体尺寸 {drawingBounds.Width:0.###} × {drawingBounds.Height:0.###} mm",
            "对照原图，核对零件形状、数量和关键尺寸；检查是否有遗漏或多余的轮廓。单位不明确时，先根据原图标注核实实际单位，不能仅凭画面大小判断。",
            InspectionScope.Document, "Contours", contours.Select(c => c.Id).ToImmutableArray());

        if (document?.UnitsUnspecified == true)
        {
            Guidance("drawing.units", "图纸单位未声明", "图纸没有声明单位，目前按毫米解释",
                "对照原图的一条已知尺寸，核实这里的尺寸确实以毫米表示。若不一致，请在 CAD 中修正单位并重新导入。",
                InspectionScope.Document, "Contours", contours.Select(c => c.Id).ToImmutableArray());
        }

        Guidance("review.selection", "加工对象",
            document is null
                ? "在工作台选择加工轮廓及内外侧"
                : $"已选 {selected.Length} 个轮廓：外边 {selected.Count(c => c.Side == CutSide.Outside)} 个，内孔 {selected.Count(c => c.Side == CutSide.Inside)} 个\n未加工 {contours.Count - selected.Length} 个轮廓；点击“查看关联轮廓”核对已选对象。",
            "在图上逐一核对勾选的加工对象。外边用于零件外轮廓，内孔用于孔或内部开口；确认母板边框和不需要加工的轮廓没有被误选。",
            InspectionScope.Generation, "Contours", selected.Select(c => c.Id).ToImmutableArray());

        Guidance("review.tool", "刀具、补偿与进给",
            document is null
                ? "刀号 T、刀长补偿 H、刀径、主轴转速和进给的含义"
                : $"{config.Tool.ToolType} · 直径 {config.Tool.Diameter:0.###} mm · T{config.Tool.ToolNumber} / H{config.Tool.LengthOffset}\n主轴 {config.Machining.SpindleSpeed} r/min · 切削进给 {config.Machining.CuttingFeed:0.###} mm/min",
            "刀号 T 指定程序使用的刀具，刀长补偿号 H 指向机床刀长补偿表中的记录；H 不是刀具长度数值。T 与 H 可以不同，“H 跟随刀号”用于保持两者编号一致。刀径用于计算刀心路线，应与实际刀具匹配。\n主轴转速以 r/min 表示；切削进给和下刀进给以 mm/min 表示，分别控制平面切削和向下进刀的速度。参数是否适合材料、刀具及机床，需要结合现场工艺判断。" +
                (document is null ? "" : $"\n当前主轴方向：{(config.Tool.SpindleDirection == SpindleDirection.Clockwise ? "顺时针" : "逆时针")}；走刀方向：{(config.Machining.CutDirection == CutDirection.Clockwise ? "顺时针" : "逆时针")}；下刀进给 {config.Machining.PlungeFeed:0.###} mm/min；封边吃料 {config.Machining.EdgeAllowance:0.###} mm。"),
            InspectionScope.Generation, nameof(ToolConfig.ToolNumber));

        Guidance("review.depth", "加工深度与安全高度",
            document is null
                ? "加工深度决定最终 Z 位置；留皮厚度决定是否分两遍加工；安全高度用于抬刀和空移"
                : $"{depthResult}\n最终深度 Z {config.Machining.CuttingDepth:0.###} mm · 留皮 {config.Machining.LeaveSkin:0.###} mm · 安全高度 Z {config.Machining.SafeZ:0.###} mm",
            $"当前 Z 零点：{(config.Machining.ZReference == ZReference.WorkpieceBottom ? "板底／垫板上表面" : "板材上表面")}；板厚 {config.Machining.BoardThickness:0.###} mm。最终 Z 是工件坐标，切入量为板面 Z 减去最终 Z；板底为零时 Z−0.10 表示切穿后再下切 0.10 mm。\n安全 Z 必须高于板面，当前高出板面 {config.Machining.SafeZ - config.SurfaceZ:0.###} mm。停车 Z 启用时不得低于安全 Z。软件没有读取压板、夹具或机床行程。\n{(config.Machining.LeaveSkin > 0 ? $"先完成所有路线的留皮层，再完成最终层；留皮层位于 Z {config.SurfaceZ - config.Machining.BoardThickness + config.Machining.LeaveSkin:0.###}。" : "当前不留皮；是否分层由「分层加工」决定。")} {(config.Machining.EntryMode == EntryMode.Ramp ? $"沿已补偿轮廓按 {config.Machining.RampLength:0.###} mm 路程斜下刀，到本层深度后完整再走一圈。" : "当前采用垂直下刀。")}",
            InspectionScope.Generation, nameof(MachiningConfig.CuttingDepth));

        string origin;
        if (!ready)
        {
            origin = "生成刀路后显示工件原点和加工范围";
        }
        else if (context.BatchResult is { Succeeded: true } batch && context.BatchResultCurrent)
        {
            if (context.SelectedBatchProgram is { } selectedProgram)
            {
                origin = $"多母板 · 母板 {selectedProgram.SheetContourId} G54 对应 CAD ({selectedProgram.Plan.Origin.X:0.###}, {selectedProgram.Plan.Origin.Y:0.###}) mm\n刀心范围 {selectedProgram.Plan.Bounds.Width:0.###} × {selectedProgram.Plan.Bounds.Height:0.###} mm";
            }
            else
            {
                var overallBounds = new Bounds2(
                    batch.Programs.Min(p => p.Plan.Origin.X + p.Plan.Bounds.MinX),
                    batch.Programs.Min(p => p.Plan.Origin.Y + p.Plan.Bounds.MinY),
                    batch.Programs.Max(p => p.Plan.Origin.X + p.Plan.Bounds.MaxX),
                    batch.Programs.Max(p => p.Plan.Origin.Y + p.Plan.Bounds.MaxY));
                origin = $"多母板 · {batch.Programs.Length} 个独立母板 G54 原点\n整体刀心范围 {overallBounds.Width:0.###} × {overallBounds.Height:0.###} mm";
            }
        }
        else
        {
            origin = $"G54 对应 CAD ({context.Plan!.Origin.X:0.###}, {context.Plan.Origin.Y:0.###}) mm\n刀心范围 {context.Plan.Bounds.Width:0.###} × {context.Plan.Bounds.Height:0.###} mm";
        }

        Guidance("review.origin", "原点与刀路", origin,
            "当前原点方式：" + (config.OriginMode switch
            {
                OriginMode.SheetLowerLeft => "指定母板左下角；加工选择变化不移动此原点。",
                OriginMode.Manual => "手动指定图纸中对应机床 X0/Y0 的坐标。",
                _ => "按所选刀心路线包围框左下角设置原点。"
            }) + "对照画布 G54 标记核对原点与刀路范围。补偿产生的负 X/Y 会保留，不能用刀心最小值代替母板角点。" + compensationDescription +
            "\n\n现场核对机床 G54、刀具、H 刀长表与装夹位置。二维播放只显示编程坐标，不包含真实偏置、夹具碰撞、行程或加减速。",
            InspectionScope.Generation, "Contours", selected.Select(c => c.Id).ToImmutableArray());

        Guidance("review.controller", "机床与控制器适配", ConfigurationDefaults.Name(config.Machine.Profile),
            controllerModes + $"刀具调用：{(config.Machine.ToolChange == ToolChangeMode.ToolOnly ? "单独 T 刀号，不输出 M06" : "T 刀号与 M06")}。" +
            (config.Machine.ParkAtEnd
                ? $"结束先停主轴并抬至 Z{config.Machine.ParkZ:0.###}，再移至 X{config.Machine.ParkX:0.###} Y{config.Machine.ParkY:0.###}，期间保留刀长补偿。"
                : "结束不移动至指定停车点。") +
            (config.Machine.EmitM17
                ? "末尾 M17 后接 M30，M17 功能由机床定义，其动作和耗时未模拟。"
                : "程序以 M30 结束。") +
            "\n\n配置随任务保存；设置里的“保存当前参数为启动默认”只影响以后启动。二维预览不读取机床偏置、实际刀具、装夹或控制器状态，换刀内部动作和时间未模拟。",
            InspectionScope.Generation);

        var documentDiagnostics = GroupDiagnostics((document?.Diagnostics ?? []).Concat(context.TaskDiagnostics));
        foreach (var diagnostic in documentDiagnostics)
            AddDiagnostic(diagnostic, InspectionScope.Document);

        var documentItems = (document?.Diagnostics ?? []).Concat(context.TaskDiagnostics).ToHashSet();
        foreach (var diagnostic in GroupDiagnostics(context.Diagnostics.Where(d => !documentItems.Contains(d))))
            AddDiagnostic(diagnostic, InspectionScope.Generation);

        return items;

        void Automatic(string id, string title, string summary, string details, InspectionStatus state,
            InspectionScope scope = InspectionScope.Generation, string? parameterKey = null, ImmutableArray<string> ids = default)
            => items.Add(new(id, title, summary, details, InspectionKind.Automatic, scope, state, false, false, false,
                parameterKey, ids.IsDefault ? [] : ids, ActionFor(parameterKey, ids), context.GenerationId, document?.Id));

        void Guidance(string id, string title, string summary, string details, InspectionScope scope,
            string? parameterKey = null, ImmutableArray<string> ids = default)
            => items.Add(new(id, title, summary, details, InspectionKind.Guidance, scope, InspectionStatus.Information,
                false, false, false, parameterKey, ids.IsDefault ? [] : ids,
                document is null ? "" : ActionFor(parameterKey, ids), context.GenerationId, document?.Id));

        void AddDiagnostic(Diagnostic diagnostic, InspectionScope scope)
        {
            var (title, guidance) = DiagnosticGuidance(diagnostic);
            var summary = diagnostic.Code.StartsWith("reader.", StringComparison.Ordinal)
                ? $"共 {diagnostic.Count} 项图纸读取提示。请按下方说明核对；原始信息可用于排查。"
                : diagnostic.Message.Replace("open or invalid linework", "未闭合或无效边线", StringComparison.Ordinal);
            var details = diagnostic.Remedy ?? guidance;
            if (diagnostic.Code.StartsWith("reader.", StringComparison.Ordinal))
                details += "\n\n原始读取信息：\n" + diagnostic.Message;
            Automatic(DiagnosticId(diagnostic), title, summary, details,
                diagnostic.Severity == DiagnosticSeverity.Error ? InspectionStatus.Blocked : InspectionStatus.Information,
                scope, diagnostic.RelatedField, diagnostic.ContourIds);
        }
    }

    public static string DiagnosticId(Diagnostic diagnostic) => "diagnostic." + diagnostic.Code + "." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(diagnostic.Message)))[..16];

    public static string ActionFor(string? parameterKey, ImmutableArray<string> ids) =>
        parameterKey == "Contours" || parameterKey == "CutSide" || !ids.IsDefaultOrEmpty
            ? "查看关联轮廓"
            : parameterKey is not null ? "修改相关参数" : "";

    public static IEnumerable<Diagnostic> GroupDiagnostics(IEnumerable<Diagnostic> diagnostics) => diagnostics
        .GroupBy(d => (d.Code, d.Severity, d.RequiresConfirmation))
        .Select(g => g.First() with
        {
            Message = string.Join("\n", g.Select(d => d.Message).Distinct().Order(StringComparer.Ordinal)),
            Count = g.Sum(d => d.Count),
            RelatedContourIds = g.SelectMany(d => d.ContourIds).Distinct().ToImmutableArray()
        });

    public static (string Title, string Guidance) DiagnosticGuidance(Diagnostic diagnostic) => diagnostic.Code switch
    {
        "units.unspecified" => ("图纸单位未声明", "当前按毫米解释，可对照原图的已知尺寸核实。若实际不是毫米，请在 CAD 中修正后重新导入。"),
        "units.converted" => ("图纸单位已换算", "软件已统一换算为毫米，请在“图纸与尺寸”中对照原图尺寸核对。"),
        "geometry.open_linework" => ("部分边线没有组成轮廓", "可对照原图检查所列图层。需要加工的边线应在 CAD 中闭合后重新导入。"),
        "geometry.ignored" => ("部分图形未用于加工", "对照原 CAD 检查忽略的实体类型，确认它们没有包含需要加工的内容。若有遗漏，请在 CAD 中转换为支持的闭合边线并重新导入。"),
        "geometry.elevation" => ("图纸已投影到平面", "核对原 CAD 的轮廓与投影后的图形一致；程序 Z 深度由当前加工参数决定。"),
        "geometry.inner_hole" => ("已自动识别内孔", "如需调整，可在轮廓列表修改加工侧。"),
        "layers.encoding" => ("部分图层名称无法识别", "对照原 CAD，通过形状和尺寸核对图层中的加工对象，避免依赖乱码名称选错轮廓。"),
        "reader.unsupported" or "reader.truncated" => ("请核对图纸是否完整", "对照原 CAD，核对形状、数量及关键尺寸，确认没有遗漏加工内容。下方原始读取信息可用于排查。"),
        "reader.reference" or "reader.notice" => ("图纸读取提示", "这是读取器提供的补充信息，可结合原 CAD 核对。"),
        "task.source_changed" => ("任务引用的图纸已变化", "请重新核对全部加工选择与内外侧设置；任务中的轮廓选择已重置。"),
        "nested_outside" => ("确认这是零件外边还是内孔", "定位关联轮廓并对照原图。如果它是孔，请返回工作台改成内孔加工，然后重新生成；若确实是独立零件，请逐一核对后确认。"),
        "plan.stale" => ("当前刀路需要更新", "返回工作台重新生成刀路，然后重新核对本次加工设置。"),
        "plan.finished_profile" => ("当前吃料值无法保留完整轮廓", "定位轮廓并核对吃料值和加工侧；必要时修正原图。修改后重新生成。"),
        "plan.tool_fit" => ("刀具无法通过部分位置", "定位轮廓并核对刀具直径和加工侧。更换合适刀具或修正加工方案后重新生成。"),
        "plan.outside_clearance" => ("零件之间的刀具间隙不足", "定位关联轮廓，核对内外侧与刀具直径；若排版间隙不足，请调整原图后重新导入。"),
        "plan.inside_relationship" => ("内孔与外边关系需要修改", "定位孔和外轮廓，核对加工侧、吃料值与原图，修正后重新生成。"),
        "plan.workholding_unmodeled" => ("仍需可靠装夹", "稳定加工顺序只能降低零件切断后移动的风险，不能替代压板、真空吸附、桥位或底部薄皮。请在机床上确认夹具和板材固定可靠后再加工。"),
        "plan.stable_order_disabled" => ("传统加工顺序已启用", "当前未启用优先保持零件稳定，逐轮廓加工可能较早切断零件。请核对装夹，或返回工作台启用稳定加工顺序后重新生成。"),
        "plan.stable_entry_fallback" => ("安全下刀点已回退", "没有找到可评分的几何安全点，软件保留了原下刀点。请在预览中核对下刀位置并确认装夹可靠。"),
        "plan.stable_sheet_unknown" => ("母板边界未能确认", "未能唯一确定母板边界，安全下刀点评估仅参考其他成品边。请核对母板设置、下刀位置和装夹。"),
        _ => (diagnostic.Severity == DiagnosticSeverity.Error ? "加工检查未通过" : "加工提示",
            "请根据具体信息修正相关轮廓或参数，然后重新生成。无法在本软件修改的图形需要回到 CAD 中处理。")
    };
}
