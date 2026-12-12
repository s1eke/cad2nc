using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Cad2Nc.Application;

/// <summary>Publish complete snapshots without exposing partially populated rows to XAML.</summary>
internal sealed class SnapshotCollection<T> : ObservableCollection<T>
{
    public void Replace(IReadOnlyList<T> next)
    {
        if (this.SequenceEqual(next)) return;
        CheckReentrancy();
        var countChanged = Count != next.Count;
        Items.Clear();
        foreach (var row in next) Items.Add(row);
        if (countChanged) OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
