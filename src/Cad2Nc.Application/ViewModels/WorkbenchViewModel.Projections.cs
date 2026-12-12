using System.Globalization;
using Cad2Nc.Core;

namespace Cad2Nc.Application.ViewModels;

public sealed partial class WorkbenchViewModel
{
    public static readonly double[] PlaybackSpeedOptions = [0.25, 0.5, 1, 2, 5, 10];

    // Page & surface flags
    public bool IsWorkbenchPage => ActivePage == AppPage.Workbench;
    public bool IsGuidePage => ActivePage == AppPage.Guide;
    public bool IsSettingsPage => ActivePage == AppPage.Settings;
    public bool IsEmptyCanvasVisible => !HasDocument && !IsNcDocument;
    public bool IsStalePlanVisible => Session.HasStalePlan && !IsNcDocument;
    public bool ShowBoardPickerHint => IsBatchOverviewPlayback && Session.CanExport;
    public string StaleReasonText => Session.DescribeStalePlan();
    public string BoardContext => IsNcDocument ? "只读" : !HasDocument ? "" :
        Session.SelectedBatchSheetId is { } id ? $"母板 {id}" :
        IsMultiBoard ? $"全部 {SheetCandidateCount} 块母板" :
        Session.Workpiece.SheetContourId is { } sheet ? $"母板 {sheet}" :
        SheetCandidateCount == 1 ? $"母板 {Session.SheetCandidates[0].Id}" : "全图";
    public string CompactScopeText => HasDocument ? $"{BoardContext}  ·  已勾选 {IncludedContourCount}/{TotalContourCount}" : BoardContext;
    public bool IsCanvasLegendVisible => HasDocument || IsNcDocument;
    public bool HasSelectedBatchProgram => Session.SelectedBatchProgram is not null;
    public bool HasSettingsError => !string.IsNullOrWhiteSpace(SettingsErrorText);
    public bool CanEditSettingsPreferences => !Gate.IsConfigurationBlocked && !Gate.IsClosingApproved;
    public bool CanPrintLabels => !Gate.IsConfigurationBlocked && !Gate.IsClosingApproved && !Session.IsNcDocument && Session.CanExport;
    public bool CanExecuteSimpleRegenerate => Session.CanGenerate && !Gate.IsConfigurationBlocked;

    // Header & Results labels
    public string ExportButtonLabel => IsMultiBoard ? "导出清单" : "导出 NC";
    public string OpenResultsButtonLabel => IsNcDocument ? "程序详情" : "查看结果";
    public string ResultsTitleText => IsNcDocument ? "NC 文件查看" : "加工结果";
    public string DiagnosticTabHeader => IsNcDocument ? "解析提示" : "诊断与提示";
    public string DiagnosticShortcutLabel => $"诊断 {DiagnosticGroups.Count}";
    public string DocumentToolTip => Session.TaskPath ?? Session.SourcePath;
    public string DiagnosticBadgeAutomationName => UiState.HasDiagnostics
        ? $"查看诊断，{UiState.DiagnosticBadgeText}"
        : "没有诊断信息";

    // ComboBox index projections for declarative WinUI binding
    public int MachineProfileIndex
    {
        get => MachineProfile == MachineProfile.LncRouter ? 0 : 1;
        set
        {
            if (value < 0) return;
            var profile = value == 0 ? MachineProfile.LncRouter : MachineProfile.LegacyFanuc;
            if (SwitchMachineProfileCommand.CanExecute(profile))
                SwitchMachineProfileCommand.Execute(profile);
        }
    }

    public int ZReferenceIndex
    {
        get => ZReference == ZReference.WorkpieceBottom ? 0 : 1;
        set
        {
            if (value < 0) return;
            ZReference = value == 0 ? ZReference.WorkpieceBottom : ZReference.WorkpieceTop;
        }
    }

    public int OriginModeIndex
    {
        get => OriginMode switch
        {
            OriginMode.SheetLowerLeft => 0,
            OriginMode.Manual => 1,
            _ => 2
        };
        set
        {
            if (value < 0) return;
            OriginMode = value switch
            {
                0 => OriginMode.SheetLowerLeft,
                1 => OriginMode.Manual,
                _ => OriginMode.ToolpathMinimum
            };
        }
    }

    public int EntryModeIndex
    {
        get => EntryMode == EntryMode.Ramp ? 0 : 1;
        set
        {
            if (value < 0) return;
            EntryMode = value == 0 ? EntryMode.Ramp : EntryMode.Vertical;
        }
    }

    public int ToolChangeModeIndex
    {
        get => ToolChangeMode == ToolChangeMode.ToolOnly ? 0 : 1;
        set
        {
            if (value < 0) return;
            ToolChangeMode = value == 0 ? ToolChangeMode.ToolOnly : ToolChangeMode.ToolWithM06;
        }
    }

    public int SpindleDirectionIndex
    {
        get => SpindleDirection == SpindleDirection.Clockwise ? 0 : 1;
        set
        {
            if (value < 0) return;
            SpindleDirection = value == 1 ? SpindleDirection.Counterclockwise : SpindleDirection.Clockwise;
        }
    }

    public int CutDirectionIndex
    {
        get => CutDirection == CutDirection.Counterclockwise ? 0 : 1;
        set
        {
            if (value < 0) return;
            CutDirection = value == 1 ? CutDirection.Clockwise : CutDirection.Counterclockwise;
        }
    }

    public int ThemeIndex
    {
        get => Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
        set
        {
            if (value < 0) return;
            Theme = value switch { 1 => "Light", 2 => "Dark", _ => "Default" };
        }
    }

    public int WorkModeIndex
    {
        get => IsAdvancedMode ? 1 : 0;
        set
        {
            if (value < 0) return;
            var advanced = value == 1;
            if (SetAdvancedModeCommand.CanExecute(advanced))
                SetAdvancedModeCommand.Execute(advanced);
        }
    }

    public SheetChoiceItem? SelectedSheetChoice
    {
        get => SheetChoices.FirstOrDefault(x => x.Id == SelectedSheetContourId) ?? SheetChoices.FirstOrDefault();
        set
        {
            if (value is not null)
                SelectedSheetContourId = value.Id;
        }
    }

    // Numeric parameter value projections (preserving rejected edits cleanly)
    public double GetParameterNumber(string field)
    {
        if (Session.TryGetRejectedNumber(field, out var rejected))
            return rejected;
        return field switch
        {
            nameof(ToolConfig.ToolNumber) => Session.Config.Tool.ToolNumber,
            nameof(ToolConfig.LengthOffset) => Session.Config.Tool.LengthOffset,
            nameof(ToolConfig.Diameter) => Session.Config.Tool.Diameter,
            nameof(MachiningConfig.SpindleSpeed) => Session.Config.Machining.SpindleSpeed,
            nameof(MachiningConfig.CuttingFeed) => Session.Config.Machining.CuttingFeed,
            nameof(MachiningConfig.PlungeFeed) => Session.Config.Machining.PlungeFeed,
            nameof(MachiningConfig.CuttingDepth) => Session.Config.Machining.CuttingDepth,
            nameof(MachiningConfig.SafeZ) => Session.Config.Machining.SafeZ,
            nameof(MachiningConfig.MaxStepDown) => Session.Config.Machining.MaxStepDown,
            nameof(MachiningConfig.LeaveSkin) => Session.Config.Machining.LeaveSkin,
            nameof(MachiningConfig.EdgeAllowance) => Session.Config.Machining.EdgeAllowance,
            nameof(MachiningConfig.BoardThickness) => Session.Config.Machining.BoardThickness,
            nameof(MachiningConfig.RampLength) => Session.Config.Machining.RampLength,
            nameof(MachiningConfig.RampFeed) => Session.Config.Machining.RampFeed,
            nameof(MachineConfig.ParkX) => Session.Config.Machine.ParkX,
            nameof(MachineConfig.ParkY) => Session.Config.Machine.ParkY,
            nameof(MachineConfig.ParkZ) => Session.Config.Machine.ParkZ,
            "ManualOriginX" => Session.Workpiece.ManualOrigin?.X ?? double.NaN,
            "ManualOriginY" => Session.Workpiece.ManualOrigin?.Y ?? double.NaN,
            _ => double.NaN
        };
    }

    // Parameter inspector conditional visibility & schematic labels
    public bool HasValidationErrors => ValidationErrors.Count > 0;
    public string ValidationSummaryText => string.Join("\n", ValidationErrors.Select(p => $"{ParameterCatalog.GetLabel(p.Key, p.Key)}：{p.Value}"));
    public bool ShowRampParameters => EntryMode == EntryMode.Ramp;
    public bool ShowParkingParameters => ParkAtEnd;
    public bool ShowSheetContourSelector => OriginMode == OriginMode.SheetLowerLeft && !IsMultiBoard;
    public bool ShowManualOriginPanel => OriginMode == OriginMode.Manual && !IsMultiBoard;
    public string PlungeFeedHeader => EntryMode == EntryMode.Ramp ? "移至板面进给" : "垂直下刀进给";
    public string MultiBoardModeText => IsMultiBoard
        ? $"检测到 {SheetCandidateCount} 块母板；每个 NC 对应一块母板，导出时使用各自左下角 G54。"
        : "";

    public string DepthSummaryText
    {
        get
        {
            if (HasReusableConfigurationErrors)
                return "请先修正参数，再计算加工层数";
            var config = Session.Config;
            var depths = NcGenerator.DepthPasses(config);
            var layers = depths.Count;
            var list = depths.Count <= 8 ? $"\n层位 Z：{string.Join("、", depths.Select(z => z.ToString("0.###")))}" : "";
            var passText = layers > 1
                ? config.Machining.LeaveSkin > 0 ? $"留皮 {config.Machining.LeaveSkin:0.###} mm │ {layers} 遍" : $"分层 {layers} 遍"
                : "单次最终深度";
            return $"切入 {config.SurfaceZ - config.Machining.CuttingDepth:0.###} mm │ {passText} │ 安全 Z 高出板面 {config.Machining.SafeZ - config.SurfaceZ:0.###} mm" + list;
        }
    }

    public string SafeDepthLabelText => HasReusableConfigurationErrors ? "安全 Z —" : $"安全 Z {Session.Config.Machining.SafeZ:0.###} mm";
    public string SurfaceDepthLabelText => HasReusableConfigurationErrors ? "板面 Z —" : $"板面 Z {Session.Config.SurfaceZ:0.###} mm";
    public string TargetDepthLabelText => HasReusableConfigurationErrors ? "目标 Z —" : $"目标 Z {Session.Config.Machining.CuttingDepth:0.###} mm";

    // Contour panel & Simple Dock selection projections
    public bool IsAllContoursMode => !ShowToolpathOrder;
    public bool CanShowToolpathOrder => Session.CanExport;
    public string ToolpathOrderTooltip => Session.CanExport ? "查看本次有效刀路的加工顺序" : "生成有效刀路后查看加工顺序";
    public int SelectedContourCount => SelectedContourIds.Count;
    public string VisibleScopeText => $"当前 {FilteredContours.Count} 项  ·  全图已勾选 {IncludedContourCount} 项";
    public string ContourSelectionSummaryText => $"选中 {SelectedContourCount} │ 加工 {IncludedContourCount} / {TotalContourCount}";
    public string ContourListCountText => returnedFromToolpathOrder
        ? "刀路待更新 │ 已返回全部轮廓"
        : $"显示 {FilteredContours.Count} / {TotalContourCount} │ 勾选参与加工";
    public string NcSourceLabel => IsNcDocument ? "NC 原文 · 只读" : "NC 预览 · 含注释";
    public string CopySourceLabel => IsNcDocument ? "复制原文" : "复制机床代码";
    public string DepthFieldLabel => Config.Machining.ZReference == ZReference.WorkpieceBottom
        ? "最终 Z · 板底零点 (mm)" : "最终 Z · 板面零点 (mm)";
    public bool HasContourFilter => ShowToolpathOrder || !string.IsNullOrWhiteSpace(ContourSearchText)
        || (!string.IsNullOrEmpty(SelectedLayerFilter) && SelectedLayerFilter != AllLayersLabel);
    public string ContourScopeText => $"当前 {FilteredContours.Count} 项  ·  全图加工 {IncludedContourCount} / {TotalContourCount}";
    public string ContourFilterText => string.Join(" · ", new[]
    {
        ShowToolpathOrder ? "加工顺序" : null,
        SelectedLayerFilter != AllLayersLabel ? SelectedLayerFilter : null,
        string.IsNullOrWhiteSpace(ContourSearchText) ? null : $"搜索 {ContourSearchText.Trim()}"
    }.Where(value => !string.IsNullOrEmpty(value)));
    public string IncludeVisibleLabel => $"加工当前显示的 {FilteredContours.Count} 个轮廓";
    public string ExcludeVisibleLabel => $"不加工当前显示的 {FilteredContours.Count} 个轮廓";
    public string OutsideSelectedLabel => $"选中 {SelectedContourCount} 项设为外侧零件";
    public string InsideSelectedLabel => $"选中 {SelectedContourCount} 项设为内侧孔";

    private ContourRow[] SelectedRowsSnapshot() =>
        Session.Contours.Where(c => selectedContourIdSet.Contains(c.Id)).ToArray();

    public string SelectedContourHeadingText
    {
        get
        {
            var selected = SelectedRowsSnapshot();
            return selected.Length == 1 ? $"选中轮廓 │ {selected[0].Id}" : $"选中 {selected.Length} 个轮廓";
        }
    }

    public bool AreSelectedOutside
    {
        get
        {
            var selected = SelectedRowsSnapshot();
            return selected.Length > 0 && selected.All(c => c.Side == CutSide.Outside);
        }
    }

    public bool AreSelectedInside
    {
        get
        {
            var selected = SelectedRowsSnapshot();
            return selected.Length > 0 && selected.All(c => c.Side == CutSide.Inside);
        }
    }

    public bool ShowSelectedSideDiagram => AreSelectedOutside || AreSelectedInside;
    public CutSide SelectedSideDiagramSide => AreSelectedInside ? CutSide.Inside : CutSide.Outside;
    public string SelectedSideSummaryText => AreSelectedOutside
        ? "外侧：保留轮廓内的零件"
        : AreSelectedInside ? "内侧：加工孔的内部" : "混合加工侧 │ 选择一侧批量应用";

    public bool? SelectedIncludedCheckState
    {
        get
        {
            var selected = SelectedRowsSnapshot();
            if (selected.Length == 0) return false;
            if (selected.All(c => c.IsIncluded)) return true;
            if (selected.All(c => !c.IsIncluded)) return false;
            return null;
        }
    }

    public Contour? SingleSelectedContour
    {
        get
        {
            var selected = SelectedRowsSnapshot();
            return selected.Length == 1 ? selected[0].Contour : null;
        }
    }

    public bool HasSingleSelectedContour => SelectedContourCount == 1;

    public string SimpleSelectedHeadingText
    {
        get
        {
            var selected = SelectedRowsSnapshot();
            return selected.Length == 1
                ? $"{selected[0].Id} │ {selected[0].SizeText}"
                : $"已选中 {selected.Length} 个轮廓";
        }
    }

    public string SimpleSelectedSubtext
    {
        get
        {
            var selected = SelectedRowsSnapshot();
            if (selected.Length == 1)
                return selected[0].IsOuterCandidate ? $"{selected[0].Layer} │ 识别为母板边框" : $"图层 {selected[0].Layer}";
            return $"其中 {selected.Count(c => c.IsIncluded)} 个参与加工";
        }
    }

    // Simple Mode dock projections
    public string SimpleFileHeading => HasDocument ? FileName : "等待打开图纸";
    public string SimpleContourSummary => HasDocument
        ? ContourScopeText
        : "打开 DWG / DXF 后自动识别加工轮廓";
    public bool ShowSimpleContourToggle => HasDocument && TotalContourCount > 0;
    public bool ShowSimpleContourPicker => ShowSimpleContourToggle && IsSimpleContoursExpanded;
    public string SimpleContourToggleArrow => IsSimpleContoursExpanded ? "▴" : "▾";
    public string SimpleParamDigest
    {
        get
        {
            var c = Session.Config;
            var profileShort = c.Machine.Profile == MachineProfile.LncRouter ? "宝元 LNC" : "通用 Fanuc";
            var skinPart = c.Machining.LeaveSkin > 0 ? $" │ 留皮 {c.Machining.LeaveSkin:0.###}mm" : "";
            return $"{profileShort} │ 板厚 {c.Machining.BoardThickness:0.###}mm │ 目标 Z{c.Machining.CuttingDepth:0.###}mm │ Ø{c.Tool.Diameter:0.###}mm{skinPart}";
        }
    }

    public string SimpleResultStatusText
    {
        get
        {
            if (Session.IsBusy) return "正在处理中，请稍候…";
            if (!HasDocument) return "打开图纸后一键生成刀路";
            if (ValidationErrors.Count > 0) return $"{ValidationErrors.Count} 项参数有误，请修正";
            if (Session.CapacityError is { } limit) return limit;
            if (IncludedContourCount == 0) return "请至少勾选 1 个参与加工的轮廓";
            if (Session.HasStalePlan) return "参数或轮廓已变化 │ 请重新生成刀路";
            if (Session.CanExport && Session.IsBatchMode && Session.BatchResult is { } batch)
                return $"多母板已就绪 │ {batch.Programs.Length} 块母板 │ 可直接导出";
            if (Session.CanExport && Session.Plan is { } plan)
                return $"刀路已就绪 │ {plan.Toolpaths.Length} 条路线 │ 可直接导出";
            if (Session.GenerationOutcome == GenerationOutcome.Failed)
                return "生成失败 │ 请查看诊断提示";
            return $"已就绪 │ 准备生成 {IncludedContourCount} 个轮廓的刀路";
        }
    }

    public string SimpleHeroActionLabel
    {
        get
        {
            if (Session.IsBusy) return "取消计算";
            if (Session.IsNcDocument) return PlaybackState.IsPlaying ? "暂停模拟" : "播放模拟";
            if (!HasDocument) return "打开图纸 (DWG / DXF / NC)";
            if (Session.CanExport && !Session.HasStalePlan) return IsMultiBoard ? $"查看导出清单（{Session.BatchResult?.Programs.Length ?? 0}）" : "导出 NC 程序";
            return Session.HasStalePlan ? "重新生成刀路 (F5)" : "生成刀路 (F5)";
        }
    }

    public bool SimpleHeroActionEnabled
    {
        get
        {
            if (Session.IsBusy) return true;
            if (Session.IsNcDocument) return Session.CanPlay;
            if (!HasDocument) return !Gate.IsConfigurationBlocked;
            if (Session.CanExport && !Session.HasStalePlan) return !Gate.IsConfigurationBlocked;
            return Session.CanGenerate && !Gate.IsConfigurationBlocked;
        }
    }

    public bool ShowSimpleRegenerate => HasDocument && !Session.IsBusy && Session.CanExport && !Session.HasStalePlan;
    public string SimplePreviewNcLabel => IsResultsDrawerOpen ? "收起结果" : "查看结果 / NC";

    // Results summary & range projections
    public bool IsOverCapacity => Session.CapacityError is not null;
    public string CapacityText => Session.CapacityError ?? string.Join("  ·  ", Session.BoardCounts.Select(b => b.Description));

    public string ImportSummaryText
    {
        get
        {
            if (Session.ImportSummary is not { } import) return "";
            var mode = import.Policy == "interactive" ? "交互容错" : "严格读取";
            var units = import.SourceUnitCode == 0 ? "未声明单位，按毫米读取" :
                $"{import.SourceUnits} × {import.MillimetresPerUnit:G12} → mm";
            var boards = import.Sheets.Length == 0 ? "未识别母板" :
                string.Join("、", import.Sheets.Take(6).Select(sheet =>
                    $"{sheet.Id}（{(sheet.Reason == "standard_size" ? "标准尺寸" : "矩形包含多个轮廓")}）")) +
                (import.Sheets.Length > 6 ? $" 等 {import.Sheets.Length} 块" : "");
            var counts = import.DiagnosticCounts;
            var merged = counts.GetValueOrDefault("geometry.duplicate_contour") + counts.GetValueOrDefault("geometry.cross_layer_duplicate");
            return $"导入 · {mode}  │  {units}  │  标准板尺寸容差 {import.SheetSizeToleranceMm:0.##} mm\n" +
                $"{boards}\n忽略实体 {counts.GetValueOrDefault("geometry.ignored")}  ·  合并重复轮廓 {merged}  ·  开放线条提示 {counts.GetValueOrDefault("geometry.open_linework")}";
        }
    }

    public string ResultRangeText
    {
        get
        {
            if (Session.IsNcDocument) return $"{Session.NcLines.Count} 行 │ {Session.NcDocument?.EncodingName} │ 只读";
            if (Session.Plan is { } plan)
                return $"{(Session.HasStalePlan ? "已过期 │ " : "")}刀心范围 {plan.Bounds.Width:0.###} × {plan.Bounds.Height:0.###} mm";
            if (Session.SelectedBatchProgram is { } selectedBatch)
                return $"{(Session.HasStalePlan ? "已过期 │ " : "")}母板 {selectedBatch.SheetContourId} │ {Session.NcLines.Count} 行";
            if (Session.IsBatchMode && Session.BatchResult is { } currentBatch)
                return $"{(Session.HasStalePlan ? "已过期 │ " : "")}多母板 │ {currentBatch.Programs.Length} 块";
            return "生成后显示加工范围与原点";
        }
    }

    public string OriginSummaryText
    {
        get
        {
            if (Session.NcDocument is { } ncDocument)
                return ncDocument.Program is { } p ? $"{p.WorkCoordinateSystem} │ 程序坐标（mm）" : "NC 原文与参数";
            if (Session.IsBatchMode && Session.BatchResult is { } batch)
                return $"多母板 │ {batch.Programs.Length} 个独立 G54";
            if (Session.Plan is { } plan)
                return $"G54 ← CAD ({plan.Origin.X:0.###}, {plan.Origin.Y:0.###}) mm\n刀心范围：{plan.Bounds.Width:0.###} × {plan.Bounds.Height:0.###} mm";
            return OriginDescriptionText;
        }
    }

    public string PlanSummaryText
    {
        get
        {
            if (Session.NcDocument is { } ncDocument)
            {
                return ncDocument.Program is { } program
                    ? $"{ncDocument.Lines.Count} 行 │ {program.Motions.Length} 个运动块 │ 移动时间约 {program.DurationSeconds / 60:0.##} min"
                    : "无法生成完整轨迹；原文和可识别参数仍可查看。";
            }
            if (Session.IsBatchMode && Session.BatchResult is { } batch)
            {
                return (Session.HasStalePlan ? "上次多母板结果已过期，请重新生成。\n" : "") +
                    string.Join("\n", batch.Programs.Select((program, index) =>
                        $"{index + 1:D2} │ {program.SheetContourId} │ {program.Plan.Toolpaths.Length} 条路线 │ {program.SuggestedFileName}"));
            }
            if (Session.Plan is not { } plan)
            {
                return Session.HasStalePlan
                    ? "设置已变化，旧结果不能导出。请重新生成。"
                    : "二维预览 │ 刀心预补偿 G40 │ 同一组刀路生成 NC";
            }
            var length = plan.Toolpaths.Sum(p => p.Length);
            var depths = NcGenerator.DepthPasses(plan.Config);
            var passes = depths.Count;
            var movement = Session.Playback.Program is { } playback ? $"编程移动约 {playback.DurationSeconds / 60:0.##} min" : $"每圈 {length:0.##} mm";
            var passText = passes > 1
                ? plan.Config.Machining.LeaveSkin > 0 ? $"留皮 {plan.Config.Machining.LeaveSkin:0.###} mm │ {passes} 遍" : $"分层 {passes} 遍"
                : "单次最终深度";
            return (Session.HasStalePlan ? "上次结果已过期，请重新生成。\n" : "") +
                $"{plan.Toolpaths.Length} 条路线 │ {passText} │ {movement}\n" +
                $"板面 Z{plan.Config.SurfaceZ:0.###} → 最终 Z{plan.Config.Machining.CuttingDepth:0.###} mm\n" +
                "未模拟材料切除、装夹或换刀内部动作" + (plan.Config.Machine.EmitM17 ? "与 M17" : "") + "。";
        }
    }

    public string CutOrderSummaryText
    {
        get
        {
            if (Session.IsNcDocument) return "";
            if (Session.IsBatchMode && Session.BatchResult is not null)
            {
                if (Session.HasStalePlan)
                    return "设置已变化，旧的多母板结果不能切换预览或导出；请重新生成刀路。";
                return Session.SelectedBatchProgram is { } selected
                    ? $"当前预览母板 {selected.SheetContourId} │ 可播放、复制该板 NC；导出时仍按母板分别生成独立 NC。"
                    : "全图静态预览 │ 点击母板任意位置或列表项即可加载该板 NC 并播放。";
            }
            if (Session.Plan is not { } plan)
                return "加工顺序：先完成留皮层，再完成最终层";
            var depths = NcGenerator.DepthPasses(plan.Config);
            var passes = depths.Count;
            var order = plan.Toolpaths.Select((path, index) => $"{index + 1}:{path.ContourId}").ToArray();
            var shownOrder = order.Length <= 16 ? string.Join(" → ", order) : string.Join(" → ", order.Take(16)) + $" → …（共 {order.Length} 条）";
            var depthSummary = passes > 1
                ? plan.Config.Machining.LeaveSkin > 0 ? "先完成全部路线的留皮层，再完成最终层。" : $"按 {passes} 个深度层加工。"
                : "每条路线一次切到最终深度。";
            return $"加工顺序：{shownOrder}\n{depthSummary}";
        }
    }

    // Playback formatted projections
    public bool IsBatchOverviewPlayback => Session.IsBatchMode && Session.SelectedBatchProgram is null;
    public bool ShowPlaybackTransportControls => !IsBatchOverviewPlayback;
    public string PlaybackToggleLabel => PlaybackState.IsPlaying ? "暂停" : "播放";
    public string PlaybackToggleAutomationName => PlaybackState.IsPlaying ? "暂停 NC" : "播放 NC";
    public double PlaybackProgressPercent => PlaybackState.Progress * 100d;

    public int PlaybackSpeedIndex
    {
        get
        {
            var speed = PlaybackState.Speed;
            for (var i = 0; i < PlaybackSpeedOptions.Length; i++)
            {
                if (Math.Abs(PlaybackSpeedOptions[i] - speed) < 0.001) return i;
            }
            return 5;
        }
        set
        {
            if (value >= 0 && value < PlaybackSpeedOptions.Length)
                SetPlaybackSpeedCommand.Execute(PlaybackSpeedOptions[value]);
        }
    }

    public string PlaybackStatusText
    {
        get
        {
            if (IsBatchOverviewPlayback)
            {
                return Session.HasStalePlan
                    ? "上次多母板结果已过期，请重新生成刀路后再预览或导出。"
                    : "多母板结果请选择一块母板以预览 NC；导出时每块母板生成独立 NC。";
            }
            var frame = Playback.Frame;
            if (frame is null || Playback.Program is null) return "";
            var motion = frame.Motion;
            var changesZ = motion.Start.IsZKnown && motion.End.IsZKnown && Math.Abs(motion.End.Z - motion.Start.Z) > .00001;
            var changesXY = Math.Abs(motion.End.X - motion.Start.X) > .00001 || Math.Abs(motion.End.Y - motion.Start.Y) > .00001;
            var action = motion.Kind == NcMotionKind.Rapid ? "空移 / 抬刀"
                : motion.Arc is not null ? "圆弧切削"
                : changesZ ? (changesXY ? "斜向下刀" : "垂直下刀")
                : "切削";
            var source = Session.IsNcDocument
                ? $"NC 第 {motion.LineIndex + 1} 行"
                : Session.SelectedBatchProgram is { } batchProgram
                    ? $"母板 {batchProgram.SheetContourId} │ NC 第 {motion.LineIndex + 1} 行"
                : motion.OperationNumber > 0
                    ? $"刀次 {motion.OperationNumber}/{motion.OperationCount} │ 路径 {motion.PathNumber} │ 第 {motion.PassNumber}/{motion.PassCount} 层 │ NC 第 {motion.LineIndex + 1} 行"
                    : $"轮廓 {motion.PathNumber} │ 第 {motion.PassNumber}/{motion.PassCount} 层 │ NC 第 {motion.LineIndex + 1} 行";
            return $"{action} │ {source} │ {FormatPlaybackDuration(Playback.PositionSeconds)} / {FormatPlaybackDuration(Playback.Program.DurationSeconds)}";
        }
    }

    public string PlaybackPositionText
    {
        get
        {
            if (IsBatchOverviewPlayback)
                return Session.HasStalePlan ? "多母板结果已过期" : "多母板静态预览";
            var frame = Playback.Frame;
            if (frame is null)
                return Session.PlaybackError is { } error ? $"无法播放：{error}" : "位置 —";
            var p = frame.Position;
            return $"X {p.X:0.000}  Y {p.Y:0.000}  " + (p.IsZKnown ? $"Z {p.Z:0.000} mm" : "Z 未指定（XY 单位 mm）");
        }
    }

    private static string FormatPlaybackDuration(double seconds) => seconds >= 86_400_000
        ? $"{seconds / 86400:0.##E+0} 天"
        : $"{Math.Floor(seconds / 60):00}:{(int)(seconds % 60):00}";

    private void NotifySelectionProjections()
    {
        foreach (var name in new[]
        {
            nameof(SelectedContourCount), nameof(VisibleScopeText), nameof(ContourSelectionSummaryText), nameof(ContourListCountText),
            nameof(ContourScopeText), nameof(HasContourFilter), nameof(ContourFilterText), nameof(SimpleContourSummary),
            nameof(IncludeVisibleLabel), nameof(ExcludeVisibleLabel), nameof(OutsideSelectedLabel), nameof(InsideSelectedLabel),
            nameof(SelectedContourHeadingText), nameof(AreSelectedOutside), nameof(AreSelectedInside),
            nameof(ShowSelectedSideDiagram), nameof(SelectedSideDiagramSide), nameof(SelectedSideSummaryText),
            nameof(SelectedIncludedCheckState), nameof(SingleSelectedContour), nameof(HasSingleSelectedContour),
            nameof(SimpleSelectedHeadingText), nameof(SimpleSelectedSubtext)
        })
        {
            OnPropertyChanged(name);
        }
    }

    private void NotifyPlaybackProjections()
    {
        foreach (var name in new[]
        {
            nameof(IsBatchOverviewPlayback), nameof(ShowPlaybackTransportControls),
            nameof(PlaybackToggleLabel), nameof(PlaybackToggleAutomationName),
            nameof(PlaybackProgressPercent), nameof(PlaybackSpeedIndex),
            nameof(PlaybackStatusText), nameof(PlaybackPositionText),
            nameof(SimpleHeroActionLabel), nameof(SimpleHeroActionEnabled)
        })
        {
            OnPropertyChanged(name);
        }
    }

    private void NotifyExtendedProjections()
    {
        foreach (var name in new[]
        {
            nameof(IsEmptyCanvasVisible), nameof(IsStalePlanVisible), nameof(IsCanvasLegendVisible),
            nameof(CompactScopeText), nameof(ShowBoardPickerHint), nameof(StaleReasonText), nameof(VisibleScopeText),
            nameof(HasSelectedBatchProgram), nameof(CanEditSettingsPreferences), nameof(CanPrintLabels),
            nameof(CanExecuteSimpleRegenerate), nameof(ExportButtonLabel), nameof(OpenResultsButtonLabel),
            nameof(ResultsTitleText), nameof(DiagnosticTabHeader), nameof(DiagnosticShortcutLabel),
            nameof(DocumentToolTip), nameof(DiagnosticBadgeAutomationName),
            nameof(MachineProfileIndex), nameof(ZReferenceIndex), nameof(OriginModeIndex),
            nameof(EntryModeIndex), nameof(ToolChangeModeIndex), nameof(SpindleDirectionIndex),
            nameof(CutDirectionIndex), nameof(ThemeIndex), nameof(WorkModeIndex), nameof(SelectedSheetChoice),
            nameof(HasValidationErrors), nameof(ValidationSummaryText), nameof(ShowRampParameters),
            nameof(ShowParkingParameters), nameof(ShowSheetContourSelector), nameof(ShowManualOriginPanel),
            nameof(PlungeFeedHeader), nameof(MultiBoardModeText), nameof(DepthSummaryText),
            nameof(SafeDepthLabelText), nameof(SurfaceDepthLabelText), nameof(TargetDepthLabelText),
            nameof(IsAllContoursMode), nameof(CanShowToolpathOrder), nameof(ToolpathOrderTooltip),
            nameof(SimpleFileHeading), nameof(DepthFieldLabel), nameof(NcSourceLabel), nameof(CopySourceLabel), nameof(ShowSimpleContourToggle),
            nameof(ShowSimpleContourPicker), nameof(SimpleContourToggleArrow), nameof(SimpleParamDigest),
            nameof(SimpleResultStatusText), nameof(SimpleHeroActionLabel), nameof(SimpleHeroActionEnabled),
            nameof(ShowSimpleRegenerate), nameof(SimplePreviewNcLabel),
            nameof(CapacityText), nameof(IsOverCapacity), nameof(ImportSummaryText), nameof(ResultRangeText), nameof(OriginSummaryText), nameof(PlanSummaryText), nameof(CutOrderSummaryText)
        })
        {
            OnPropertyChanged(name);
        }
        NotifySelectionProjections();
        NotifyPlaybackProjections();
    }
}
