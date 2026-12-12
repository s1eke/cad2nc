using System.Collections.Immutable;

namespace Cad2Nc.Core;

/// <summary>Immutable board membership. Only the selection is recounted after an edit.</summary>
public sealed class PlanningCapacity
{
    private readonly ImmutableArray<(string Board, ImmutableArray<string> Members)> groups;

    public PlanningCapacity(CadDocument document, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var sheets = SheetGeometry.FindSheetCandidates(document);
        if (sheets.Count <= 1)
        {
            groups = [(string.Empty, [.. document.Contours.Select(c => c.Id)])];
            return;
        }

        var index = new BoardAssignmentIndex(sheets);
        var boards = sheets.ToDictionary(sheet => sheet.Id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var contour in document.Contours)
        {
            token.ThrowIfCancellationRequested();
            if (boards.ContainsKey(contour.Id)) continue;
            var matches = index.Match(contour);
            // Missing/ambiguous membership is diagnosed by the batch generator.
            if (matches.Length == 1) boards[matches[0].Id].Add(contour.Id);
        }
        groups = [.. sheets.Select(sheet => (sheet.Id, boards[sheet.Id].ToImmutableArray()))];
    }

    public ImmutableArray<BoardSelectionCount> Count(IReadOnlyDictionary<string, ContourSelection> selection)
    {
        var result = ImmutableArray.CreateBuilder<BoardSelectionCount>(groups.Length);
        foreach (var (board, members) in groups)
        {
            var included = 0;
            foreach (var id in members)
                if (selection.TryGetValue(id, out var item) && item.Included) included++;
            result.Add(new(board, included));
        }
        return result.MoveToImmutable();
    }
}

public sealed record BoardSelectionCount(string Board, int Count)
{
    public bool ExceedsLimit => Count > ToolpathPlanner.MaxSelectedContours;
    public string Description => $"{(Board.Length > 0 ? "母板 " + Board : "单板")} {Count} / {ToolpathPlanner.MaxSelectedContours}";
}
