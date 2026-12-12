using System.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;

namespace Cad2Nc.App.Views;

/// <summary>Random-access WinUI item source. Keep only rows still referenced by list containers.</summary>
internal sealed class NcPreviewRows(IReadOnlyList<string> lines, Brush active, Brush marker, Brush clear) : IList
{
    // IndexOf is used by ScrollIntoView. Never walk the entire NC for a seek.
    private readonly Dictionary<int, WeakReference<NcPreviewRow>> realized = [];
    private int activeIndex = -1;
    private int pruneAt = 512;
    public int Count => lines.Count;

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public object this[int index]
    {
        get
        {
            if (TryGet(index) is { } existing) return existing;
            var row = new NcPreviewRow(lines[index], index + 1, active, marker, clear)
                { IsActive = index == activeIndex };
            if (realized.Count >= pruneAt)
            {
                foreach (var pair in realized)
                    if (!pair.Value.TryGetTarget(out _)) realized.Remove(pair.Key);
                pruneAt = Math.Max(512, realized.Count * 2);
            }
            realized[index] = new WeakReference<NcPreviewRow>(row);
            return row;
        }
        set => throw new NotSupportedException();
    }

    private NcPreviewRow? TryGet(int i) =>
        realized.TryGetValue(i, out var reference) && reference.TryGetTarget(out var row) ? row : null;

    public void Highlight(int index)
    {
        if (activeIndex == index) return;
        if (TryGet(activeIndex) is { } previous) previous.IsActive = false;
        activeIndex = index;
        if (TryGet(index) is { } current) current.IsActive = true;
    }

    public int IndexOf(object? value) => value is NcPreviewRow row && ReferenceEquals(TryGet(row.LineNumber - 1), row)
        ? row.LineNumber - 1 : -1;
    public bool Contains(object? value) => IndexOf(value) >= 0;
    public IEnumerator GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }
    public void CopyTo(Array array, int index)
    {
        for (var i = 0; i < Count; i++) array.SetValue(this[i], index + i);
    }
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}

public sealed class NcPreviewRow(string code, int lineNumber, Brush activeBrush, Brush markerBrush, Brush clearBrush) : ObservableObject
{
    private bool active;
    public string Code { get; } = code;
    public int LineNumber { get; } = lineNumber;
    public bool IsActive
    {
        get => active;
        set
        {
            if (SetProperty(ref active, value))
            {
                OnPropertyChanged(nameof(ActiveBackground));
                OnPropertyChanged(nameof(ActiveMarkerBrush));
            }
        }
    }
    public Brush ActiveBackground => IsActive ? activeBrush : clearBrush;
    public Brush ActiveMarkerBrush => IsActive ? markerBrush : clearBrush;
}
