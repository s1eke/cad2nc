using System.Collections.ObjectModel;
using Cad2Nc.Core;

namespace Cad2Nc.Application.ViewModels;

/// <summary>Focus and visible rows are transient. Only edits to session rows affect machining.</summary>
public sealed class ContourListViewModel(WorkbenchSession session)
{
    private readonly SnapshotCollection<ContourRow> filtered = [];
    private readonly SnapshotCollection<string> selectedIds = [];
    private readonly SnapshotCollection<string> layers = [];
    private readonly Dictionary<string, (int Order, string Label)> orders = new(StringComparer.Ordinal);
    private object? orderSource;
    private Dictionary<string, ContourRow> byId = new(StringComparer.Ordinal);

    public ObservableCollection<ContourRow> FilteredContours => filtered;
    public ObservableCollection<string> SelectedContourIds => selectedIds;
    public ObservableCollection<string> AvailableLayers => layers;
    public bool IsFiltering { get; private set; }
    internal ContourRow[] SelectedRows { get; private set; } = [];

    internal void Reload()
    {
        byId = session.Contours.ToDictionary(row => row.Id, StringComparer.Ordinal);
        layers.Replace([WorkbenchViewModel.AllLayersLabel, .. session.Contours.Select(row => row.Layer)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
        orderSource = null;
        orders.Clear();
    }

    internal bool Select(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var selection = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (selectedIds.SequenceEqual(selection)) return false;
        var wanted = selection.ToHashSet(StringComparer.Ordinal);
        foreach (var row in SelectedRows)
            if (!wanted.Contains(row.Id)) row.IsFocused = false;
        SelectedRows = selection.Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
        foreach (var row in SelectedRows) row.IsFocused = true;
        selectedIds.Replace(selection);
        return true;
    }

    internal void RefreshOrder()
    {
        object? source = session.CanExport ? (object?)session.Plan ?? session.BatchResult : null;
        if (ReferenceEquals(source, orderSource)) return;
        orderSource = source;
        orders.Clear();
        if (source is ToolpathPlan plan) AddPlan(plan, "");
        if (source is BatchNcGenerationResult batch)
            foreach (var board in batch.Programs) AddPlan(board.Plan, board.SheetContourId + " · ");

        foreach (var row in session.Contours)
            row.ToolpathOrderText = orders.TryGetValue(row.Id, out var order) ? order.Label : "";

        void AddPlan(ToolpathPlan plan, string prefix)
        {
            var passes = NcGenerator.DepthPasses(plan.Config).Count;
            for (var i = 0; i < plan.Toolpaths.Length; i++)
                orders.TryAdd(plan.Toolpaths[i].ContourId, (orders.Count, $"{prefix}#{i + 1:D2} │ {passes} 遍"));
        }
    }

    internal void Filter(string search, string layer, bool inMachiningOrder)
    {
        var query = search.Trim();
        var filterByLayer = !string.IsNullOrEmpty(layer) && !string.Equals(layer, WorkbenchViewModel.AllLayersLabel, StringComparison.Ordinal);

        IEnumerable<ContourRow> rows = session.Contours.Where(row =>
            (!filterByLayer || string.Equals(row.Layer, layer, StringComparison.Ordinal)) &&
            (string.IsNullOrEmpty(query) ||
             row.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Layer.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.SizeText.Contains(query, StringComparison.OrdinalIgnoreCase)));

        if (inMachiningOrder && orders.Count > 0)
            rows = rows.Where(row => orders.ContainsKey(row.Id)).OrderBy(row => orders[row.Id].Order);

        IsFiltering = true;
        try
        {
            filtered.Replace(rows.ToArray());
        }
        finally
        {
            IsFiltering = false;
        }
    }
}
