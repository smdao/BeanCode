using System.Globalization;

namespace BeanCode.Cli.Tui;

internal enum DiffKind { Same, Added, Removed }

internal readonly record struct DiffLine(DiffKind Kind, string Text, int OldNumber, int NewNumber);

/// <summary>A line diff of an edit (old text → new text) and its colored rendering with line numbers.</summary>
internal static class Diff
{
    /// <summary>The lines of <paramref name="oldText"/> and <paramref name="newText"/> matched by their longest common subsequence.</summary>
    public static List<DiffLine> Lines(string oldText, string newText)
    {
        var a = Split(oldText);
        var b = Split(newText);
        // Large edits: skip the quadratic table and show all old lines removed, all new lines added.
        if ((long)a.Length * b.Length > 4_000_000)
            return [.. a.Select((l, i) => new DiffLine(DiffKind.Removed, l, i, -1)), .. b.Select((l, i) => new DiffLine(DiffKind.Added, l, -1, i))];
        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var result = new List<DiffLine>();
        int x = 0, y = 0;
        while (x < a.Length && y < b.Length)
        {
            if (a[x] == b[y])
            {
                result.Add(new DiffLine(DiffKind.Same, a[x], x, y));
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                result.Add(new DiffLine(DiffKind.Removed, a[x], x, -1));
                x++;
            }
            else
            {
                result.Add(new DiffLine(DiffKind.Added, b[y], -1, y));
                y++;
            }
        }
        while (x < a.Length)
            result.Add(new DiffLine(DiffKind.Removed, a[x], x++, -1));
        while (y < b.Length)
            result.Add(new DiffLine(DiffKind.Added, b[y], -1, y++));
        return result;
    }

    static string[] Split(string text) => text.Length == 0 ? [] : text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    /// <summary>The 1-based line where <paramref name="text"/> starts in the file, or 1 when it cannot be found.</summary>
    public static int FindLine(string path, string text)
    {
        try
        {
            if (text.Length == 0 || !File.Exists(path) || new FileInfo(path).Length > 10_000_000)
                return 1;
            var content = File.ReadAllText(path).Replace("\r\n", "\n");
            var at = content.IndexOf(text.Replace("\r\n", "\n"), StringComparison.Ordinal);
            return at < 0 ? 1 : content.AsSpan(0, at).Count('\n') + 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return 1;
        }
    }

    /// <summary>
    /// Rows like Claude Code's diff: a line number, the sign, the text; removed rows on red, added rows on green, filled to the width.
    /// Unchanged lines show as context.
    /// </summary>
    public static List<string> Render(List<DiffLine> diff, int firstLine, int width, int maxRows)
    {
        var last = firstLine + diff.Count;
        var numberWidth = Math.Max(3, last.ToString(CultureInfo.InvariantCulture).Length);
        var rows = new List<string>();
        int oldLine = firstLine, newLine = firstLine;
        foreach (var d in diff)
        {
            if (rows.Count >= maxRows)
            {
                rows.Add(Ansi.Dim($"… +{diff.Count - maxRows} lines (ctrl+o to expand)"));
                break;
            }
            var text = ConsoleText.Sanitize(d.Text).Replace("\t", "    ");
            string number, sign;
            switch (d.Kind)
            {
                case DiffKind.Removed:
                    number = oldLine++.ToString(CultureInfo.InvariantCulture);
                    sign = "-";
                    break;
                case DiffKind.Added:
                    number = newLine++.ToString(CultureInfo.InvariantCulture);
                    sign = "+";
                    break;
                default:
                    number = newLine.ToString(CultureInfo.InvariantCulture);
                    oldLine++;
                    newLine++;
                    sign = " ";
                    break;
            }
            var body = TextWidth.Pad(number.PadLeft(numberWidth) + " " + sign + " " + text, width);
            rows.Add(d.Kind switch
            {
                DiffKind.Removed => Ansi.Bg(Theme.DiffRemoved, body),
                DiffKind.Added => Ansi.Bg(Theme.DiffAdded, body),
                _ => Ansi.Dim(number.PadLeft(numberWidth)) + "   " + TextWidth.Truncate(text, width - numberWidth - 3),
            });
        }
        return rows;
    }
}
