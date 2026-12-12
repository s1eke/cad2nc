using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;

namespace Cad2Nc.Core;

/// <summary>Use the same exact containment predicate for workbench capacity and batch planning.</summary>
internal sealed class BoardAssignmentIndex
{
    private readonly IReadOnlyList<Contour> sheets;
    private readonly Dictionary<string, Polygon> sheetGeometry;
    private readonly Dictionary<string, IPreparedGeometry> preparedSheets;
    private readonly STRtree<int> sheetIndex = new();

    public BoardAssignmentIndex(IReadOnlyList<Contour> sheets)
    {
        this.sheets = sheets;
        sheetGeometry = sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Geometry,
            StringComparer.Ordinal);
        preparedSheets = sheets.ToDictionary(sheet => sheet.Id,
            sheet => PreparedGeometryFactory.Prepare(sheetGeometry[sheet.Id]), StringComparer.Ordinal);

        for (var i = 0; i < sheets.Count; i++)
            sheetIndex.Insert(sheetGeometry[sheets[i].Id].EnvelopeInternal, i);
        sheetIndex.Build();
    }

    public Contour[] Match(Contour contour)
    {
        var contourGeometry = contour.Geometry;
        var contourEnvelope = contourGeometry.EnvelopeInternal;
        return sheetIndex.Query(contourEnvelope).Order().Select(i => sheets[i]).Where(sheet =>
            sheetGeometry[sheet.Id].EnvelopeInternal.Covers(contourEnvelope) &&
            preparedSheets[sheet.Id].Covers(contourGeometry)).ToArray();
    }

    public IEnumerable<(Contour First, Contour Second)> OverlappingPairs(CancellationToken cancellationToken)
    {
        for (var i = 0; i < sheets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var polygon = sheetGeometry[sheets[i].Id];
            foreach (var j in sheetIndex.Query(polygon.EnvelopeInternal).Where(j => j > i).Order())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (polygon.Intersection(sheetGeometry[sheets[j].Id]).Area > GeometryTolerances.OverlappingSheetAreaEpsilon)
                    yield return (sheets[i], sheets[j]);
            }
        }
    }
}
