namespace Cad2Nc.Core;

/// <summary>
/// Deterministic Union-Find with path halving and lowest-index root selection.
/// </summary>
internal sealed class DisjointSet
{
    private readonly int[] parent;

    public DisjointSet(int count)
    {
        parent = new int[count];
        for (var i = 0; i < count; i++) parent[i] = i;
    }

    public int Find(int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    public void Union(int a, int b)
    {
        var ra = Find(a);
        var rb = Find(b);
        if (ra == rb) return;
        if (ra < rb) parent[rb] = ra;
        else parent[ra] = rb;
    }
}
