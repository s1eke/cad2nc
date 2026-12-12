using System.Collections.Immutable;
using NetTopologySuite.Geometries;

namespace Cad2Nc.Core;

public sealed record ImportLimits
{
    public long MaxDwgFileBytes { get; init; } = 128L * 1024 * 1024;
    public long MaxDxfFileBytes { get; init; } = 256L * 1024 * 1024;
    public int MaxEntityVertices { get; init; } = 250_000;
    public int MaxDocumentVertices { get; init; } = 2_000_000;
    public int MaxMachiningEntities { get; init; } = 50_000;
    public int MaxClosedContours { get; init; } = 2_500;
    public int MaxInsertDepth { get; init; } = 64;
    public long MaxTopologyCandidates { get; init; } = 2_000_000;
    public long MaxTopologyQueryResults { get; init; } = 4_000_000;
    public int MaxDiagnosticBytes { get; init; } = 4 * 1024 * 1024;
    public double MaxSpan { get; init; } = 1_000_000;
    public double MaxAbsoluteCoordinate { get; init; } = 10_000_000_000;
}

public sealed record ImportOptions
{
    public double FlatteningTolerance { get; init; } = 0.05;
    public double SnapTolerance { get; init; } = 0.01;
    public bool TolerantRecovery { get; init; } = false;
    internal double SheetSizeToleranceMm => TolerantRecovery ? 0.1 : 0.01;
    public ImportLimits Limits { get; init; } = new();
    public static ImportOptions Interactive() => new() { TolerantRecovery = true };
    internal void Validate()
    {
        if (!double.IsFinite(FlatteningTolerance) || FlatteningTolerance <= 0 || !double.IsFinite(SnapTolerance) || SnapTolerance < 0)
            throw new ArgumentOutOfRangeException(nameof(FlatteningTolerance), "Import tolerances must be finite and positive (snap may be zero).");
        if (Limits is null || Limits.MaxEntityVertices < 2 || Limits.MaxDocumentVertices < 2 || Limits.MaxMachiningEntities < 1 ||
            Limits.MaxClosedContours < 1 || Limits.MaxInsertDepth < 1 || Limits.MaxDwgFileBytes < 1 || Limits.MaxDxfFileBytes < 1 ||
            Limits.MaxTopologyCandidates < 1 || Limits.MaxTopologyQueryResults < 1 || Limits.MaxDiagnosticBytes < 1 ||
            !double.IsFinite(Limits.MaxSpan) || Limits.MaxSpan <= 0 || !double.IsFinite(Limits.MaxAbsoluteCoordinate) || Limits.MaxAbsoluteCoordinate <= 0)
            throw new ArgumentOutOfRangeException(nameof(Limits));
    }
}

/// <summary>Deterministic, millimetre-based conversion of CAD primitives to independent closed boundaries.</summary>
public sealed class CadGeometryExtractor
{
    private readonly ImportOptions options;
    private readonly GeometryFactory factory = new();

    public CadGeometryExtractor(ImportOptions? options = null)
    {
        this.options = options ?? new();
        this.options.Validate();
    }

    public CadImportResult Extract(ACadSharp.CadDocument drawing, string sourcePath = "", string sourceHash = "",
        IEnumerable<Diagnostic>? diagnostics = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(drawing);
        cancellationToken.ThrowIfCancellationRequested();
        var messages = (diagnostics ?? []).ToList();
        var unitCode = (int)drawing.Header.InsUnits;
        var scale = MillimetreScale(unitCode);
        if (unitCode == 0) messages.Add(new("units.unspecified", "图纸未声明单位，请确认按毫米解释。", DiagnosticSeverity.Warning));
        else if (Math.Abs(scale - 1) > 1e-12) messages.Add(new("units.converted", $"图纸坐标已按 {scale:G12} 倍换算为毫米。", DiagnosticSeverity.Information));
        var flattener = new CadEntityFlattener(options, cancellationToken);
        var lines = flattener.Flatten(drawing, scale);
        messages.AddRange(flattener.Diagnostics);
        if (Math.Abs(flattener.Elevation) > Math.Max(options.FlatteningTolerance, options.SnapTolerance) &&
            !flattener.Diagnostics.Any(d => d.Code == "geometry.multi_z_projected"))
            messages.Add(new("geometry.elevation", "同一非零标高的平面图形已投影到 XY；NC 的 Z 由加工深度控制。", RequiresConfirmation: true));
        if (flattener.Ignored.Count > 0)
            messages.Add(new("geometry.ignored", "已忽略非加工实体：" + string.Join("，", flattener.Ignored.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} × {p.Value}")),
                RequiresConfirmation: true, Count: flattener.Ignored.Values.Sum()));
        var polygons = Polygonize(lines, messages, cancellationToken);
        var sheets = new List<SheetMatch>();
        var contours = ContourClassifier.ClassifyContours(polygons, options, cancellationToken, sheets);
        foreach (var contour in contours.Where(c => c.DefaultCutSide == CutSide.Inside))
            messages.Add(new("geometry.inner_hole", "已识别为零件内孔，默认设为内侧加工，可手动修改。",
                DiagnosticSeverity.Information, contour.Id));
        for (var i = 0; i < polygons.Count; i++)
            if (polygons[i].MergedCount > 0)
                messages.Add(new("geometry.duplicate_contour",
                    $"图层「{polygons[i].Layer}」已合并 {polygons[i].MergedCount} 个重复提取的轮廓，保留 {contours[i].Id}，仅加工一次。",
                    DiagnosticSeverity.Information, contours[i].Id, Count: polygons[i].MergedCount));
        if (contours.Length == 0) messages.Add(new("geometry.no_contours", "没有找到闭合加工轮廓。"));
        if (contours.Any(c => c.Layer.Contains('\ufffd')))
            messages.Add(new("layers.encoding", "部分图层名称无法正确解码。", RequiresConfirmation: true));
        return new(new(sourcePath, sourceHash, contours, messages.ToImmutableArray(), unitCode == 0))
        {
            Summary = new(options.TolerantRecovery ? "interactive" : "strict", unitCode,
                drawing.Header.InsUnits.ToString(), scale, options.SheetSizeToleranceMm, [.. sheets],
                messages.GroupBy(d => d.Code).ToImmutableSortedDictionary(g => g.Key, g => g.Sum(d => d.Count), StringComparer.Ordinal))
        };
    }

    internal sealed record RingRecord(string Layer, Polygon Polygon, string[] Types, int MergedCount = 0);

    private List<RingRecord> Polygonize(List<CadLineRecord> records, List<Diagnostic> diagnostics, CancellationToken token)
    {
        var result = new List<RingRecord>();
        var seenRings = new Dictionary<string, string>(StringComparer.Ordinal);
        var crossLayerDuplicates = new Dictionary<(string Previous, string Current), int>();
        var minimumIssueLength = Math.Max(options.SnapTolerance * .1, 1e-8);
        var layerPolygonizer = new TolerantLayerPolygonizer(options, factory);
        foreach (var layerGroup in records.GroupBy(r => r.Layer).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var layer = layerGroup.Key;
            var sourceLines = layerGroup.ToArray();
            if (options.TolerantRecovery)
            {
                layerPolygonizer.PolygonizeLayerTolerant(layer, sourceLines, minimumIssueLength, result, seenRings, crossLayerDuplicates, diagnostics, token);
                continue;
            }
            layerPolygonizer.PolygonizeLayerStrict(layer, sourceLines, minimumIssueLength, result, seenRings, diagnostics, token);
        }
        var ordered = result
            .OrderBy(r => r.Layer, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Layer, StringComparer.Ordinal)
            .ThenByDescending(r => r.Polygon.Area)
            .ThenBy(r => r.Polygon.EnvelopeInternal.MinX)
            .ThenBy(r => r.Polygon.EnvelopeInternal.MinY)
            .ThenBy(r => r.Polygon.EnvelopeInternal.MaxX)
            .ThenBy(r => r.Polygon.EnvelopeInternal.MaxY)
            .ToList();
        var merged = DuplicateRingMerger.MergeDuplicateRings(ordered, options, token, crossLayerDuplicates);
        foreach (var ((previousLayer, layer), count) in crossLayerDuplicates
            .OrderBy(p => p.Key.Current, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key.Current, StringComparer.Ordinal)
            .ThenBy(p => p.Key.Previous, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key.Previous, StringComparer.Ordinal))
        {
            diagnostics.Add(new("geometry.cross_layer_duplicate",
                $"图层「{layer}」与「{previousLayer}」存在完全重合的重复轮廓，已自动去重保留「{previousLayer}」的轮廓，请确认图层。",
                DiagnosticSeverity.Warning, RequiresConfirmation: true, Count: count));
        }
        return merged;
    }

    internal List<RingRecord> MergeDuplicateRings(List<RingRecord> records, CancellationToken token = default) =>
        DuplicateRingMerger.MergeDuplicateRings(records, options, token, crossLayerDuplicates: null);

    private static double MillimetreScale(int unit) => unit switch
    {
        0 or 4 => 1, 1 => 25.4, 2 => 304.8, 3 => 1_609_344, 5 => 10, 6 => 1000, 7 => 1_000_000,
        8 => .0000254, 9 => .0254, 10 => 914.4, 11 => .0000001, 12 => .000001, 13 => .001,
        14 => 100, 15 => 10_000, 16 => 100_000, 17 => 1_000_000_000_000,
        18 => 149_597_870_700_000, 19 => 9.4607304725808e18, 20 => 3.0856775814913673e19,
        21 => 1_200_000.0 / 3937, 22 => 100_000.0 / 3937, 23 => 3_600_000.0 / 3937, 24 => 6_336_000_000.0 / 3937,
        _ => throw new CadImportException($"Unsupported CAD unit code {unit}.")
    };
}
