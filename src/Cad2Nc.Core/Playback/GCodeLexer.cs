using System.Globalization;
using System.Text;

namespace Cad2Nc.Core;

/// <summary>
/// Shared G-code block comment stripping, word lexing, and modal G-group lookup
/// designed to minimize per-line heap allocations across multi-million-line programs.
/// </summary>
internal static class GCodeLexer
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static int GGroup(double value) => value switch
    {
        0 or 1 or 2 or 3 => 1,
        17 => 2,
        90 or 91 => 3,
        90.1 or 91.1 => 4,
        94 => 5,
        20 or 21 => 6,
        40 => 7,
        43 or 49 => 8,
        80 => 10,
        54 or 55 or 56 or 57 or 58 or 59 => 12,
        _ => 0
    };

    /// <summary>
    /// Strips inline parentheses comments and trailing ';' comments.
    /// Avoids allocating a <see cref="StringBuilder"/> or new <see cref="string"/> when the line has no comment markers.
    /// </summary>
    public static ReadOnlySpan<char> StripCommentsSpan(
        string raw,
        int lineIndex,
        StringBuilder scratch,
        Action<string>? onComment = null)
    {
        var span = raw.AsSpan();
        var marker = span.IndexOfAny('(', ')', ';');
        if (marker < 0) return span.Trim();

        // Fast path: line only has a trailing ';' comment and no parentheses before it.
        if (span[marker] == ';')
            return span[..marker].Trim();

        scratch.Clear();
        scratch.EnsureCapacity(span.Length);
        if (marker > 0) scratch.Append(span[..marker]);
        for (var index = marker; index < span.Length; index++)
        {
            var ch = span[index];
            if (ch == ';') break;
            if (ch == ')') throw Error(lineIndex, "注释括号不匹配。");
            if (ch != '(') { scratch.Append(ch); continue; }
            var closeOffset = span[(index + 1)..].IndexOf(')');
            if (closeOffset < 0) throw Error(lineIndex, "注释括号不匹配。");
            var close = index + 1 + closeOffset;
            var commentSpan = span.Slice(index + 1, closeOffset);
            if (commentSpan.Contains('(')) throw Error(lineIndex, "注释括号不匹配。");
            if (onComment is not null)
                onComment(commentSpan.Trim().ToString());
            scratch.Append(' ');
            index = close;
        }
        return scratch.ToString().AsSpan().Trim();
    }

    public static string StripComments(string raw, int lineIndex, Action<string>? onComment = null)
    {
        var scratch = new StringBuilder();
        var stripped = StripCommentsSpan(raw, lineIndex, scratch, onComment);
        return stripped.Length == raw.Length ? raw : stripped.ToString();
    }

    /// <summary>
    /// Reads G-code letter/number words into a caller-owned reusable list.
    /// </summary>
    public static void ReadWords(ReadOnlySpan<char> block, int lineIndex, List<(char Letter, double Value)> destination)
    {
        destination.Clear();
        var index = 0;
        while (index < block.Length)
        {
            if (destination.Count >= NcPlaybackLimits.MaxWordsPerBlock)
                throw Error(lineIndex, "单行 NC 字段超过 256 个，暂不能解析。");
            if (char.IsWhiteSpace(block[index])) { index++; continue; }
            var letter = char.ToUpperInvariant(block[index++]);
            if (letter is < 'A' or > 'Z') throw Error(lineIndex, "无法识别 NC 指令。");
            while (index < block.Length && char.IsWhiteSpace(block[index])) index++;
            var start = index;
            if (index < block.Length && block[index] is '+' or '-') index++;
            while (index < block.Length && (char.IsAsciiDigit(block[index]) || block[index] == '.')) index++;
            if (!double.TryParse(block.Slice(start, index - start),
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, Invariant, out var value) ||
                !double.IsFinite(value))
                throw Error(lineIndex, $"{letter} 数值无效。");
            destination.Add((letter, value));
        }
    }

    public static List<(char Letter, double Value)> ReadWords(string block, int lineIndex)
    {
        var words = new List<(char, double)>();
        ReadWords(block.AsSpan(), lineIndex, words);
        return words;
    }

    public static string Number(double value) => value.ToString("0.###############", Invariant);

    public static InvalidDataException Error(int lineIndex, string message) => new($"NC 第 {lineIndex + 1} 行：{message}");
}
