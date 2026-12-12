using System.Collections;

namespace Cad2Nc.Core;

/// <summary>Read-only line index over the original text. Strings are allocated only for requested rows.</summary>
public sealed class NcSourceLines : IReadOnlyList<string>
{
    private readonly string source;
    private readonly int[] starts;
    public int Count => starts.Length;

    internal NcSourceLines(string source, bool includeTrailingEmpty, int maxLines, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
        var offsets = new List<int>();
        for (var start = 0; start < source.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offsets.Count >= maxLines) throw new InvalidDataException($"NC 程序超过 {maxLines / 10000} 万行，暂不能打开。");
            offsets.Add(start);
            var length = source.AsSpan(start).IndexOfAny('\r', '\n');
            if (length < 0) break;
            start += length + 1;
            if (source[start - 1] == '\r' && start < source.Length && source[start] == '\n') start++;
            if (includeTrailingEmpty && start == source.Length) offsets.Add(start);
        }
        starts = offsets.ToArray();
    }

    public string this[int index] => GetSpan(index).ToString();

    internal ReadOnlySpan<char> GetSpan(int index)
    {
        var start = starts[index];
        var end = index + 1 == Count ? source.Length : starts[index + 1];
        while (end > start && source[end - 1] is '\r' or '\n') end--;
        return source.AsSpan(start, end - start);
    }

    public IEnumerator<string> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
