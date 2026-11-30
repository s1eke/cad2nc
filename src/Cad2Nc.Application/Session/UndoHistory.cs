namespace Cad2Nc.Application;

/// <summary>
/// Generic bounded undo/redo snapshot stack with structural dirty tracking.
/// Avoids JSON serialization overhead when evaluating dirty state.
/// </summary>
public sealed class UndoHistory<T> where T : class
{
    private readonly int maxDepth;
    private readonly IEqualityComparer<T> comparer;
    private readonly LinkedList<T> undo = new();
    private readonly LinkedList<T> redo = new();

    public UndoHistory(int maxDepth = 100, IEqualityComparer<T>? comparer = null)
    {
        if (maxDepth <= 0) throw new ArgumentOutOfRangeException(nameof(maxDepth), "Undo depth must be positive.");
        this.maxDepth = maxDepth;
        this.comparer = comparer ?? EqualityComparer<T>.Default;
    }

    public T? Current { get; private set; }
    public T? Saved { get; private set; }
    public int UndoCount => undo.Count;
    public int RedoCount => redo.Count;
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public bool IsDirty { get; private set; }

    public void Reset(T? current, T? saved = null)
    {
        undo.Clear();
        redo.Clear();
        Current = current;
        Saved = saved;
        UpdateDirtyFlag();
    }

    public bool Record(T next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (Current is not null && comparer.Equals(Current, next))
            return false;

        if (Current is not null)
            PushBounded(undo, Current);
        redo.Clear();
        Current = next;
        UpdateDirtyFlag();
        return true;
    }

    public bool TryUndo(T currentBeforeUndo, out T restored)
    {
        ArgumentNullException.ThrowIfNull(currentBeforeUndo);
        if (undo.Count == 0)
        {
            restored = null!;
            return false;
        }

        PushBounded(redo, currentBeforeUndo);
        restored = PopLast(undo);
        Current = restored;
        UpdateDirtyFlag();
        return true;
    }

    public bool TryRedo(T currentBeforeRedo, out T restored)
    {
        ArgumentNullException.ThrowIfNull(currentBeforeRedo);
        if (redo.Count == 0)
        {
            restored = null!;
            return false;
        }

        PushBounded(undo, currentBeforeRedo);
        restored = PopLast(redo);
        Current = restored;
        UpdateDirtyFlag();
        return true;
    }

    public void SyncCurrent(T current)
    {
        ArgumentNullException.ThrowIfNull(current);
        Current = current;
        UpdateDirtyFlag();
    }

    public void MarkSaved(T savedSnapshot)
    {
        ArgumentNullException.ThrowIfNull(savedSnapshot);
        Saved = savedSnapshot;
        UpdateDirtyFlag();
    }

    public bool IsDirtyAgainst(T current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return Saved is null || !comparer.Equals(current, Saved);
    }

    private void UpdateDirtyFlag()
    {
        IsDirty = Current is not null && (Saved is null || !comparer.Equals(Current, Saved));
    }

    private void PushBounded(LinkedList<T> stack, T snapshot)
    {
        stack.AddLast(snapshot);
        while (stack.Count > maxDepth)
            stack.RemoveFirst();
    }

    private static T PopLast(LinkedList<T> stack)
    {
        var item = stack.Last!.Value;
        stack.RemoveLast();
        return item;
    }
}
