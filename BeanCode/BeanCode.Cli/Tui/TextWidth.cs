using System.Globalization;
using System.Text;

namespace BeanCode.Cli.Tui;

/// <summary>
/// Measures, cuts and wraps text the way a terminal lays it out: ANSI escape sequences take no space, combining marks (Vietnamese
/// tone marks typed as separate characters, variation selectors, zero-width joiners) take none, and CJK, Hangul and emoji take two cells.
/// </summary>
internal static class TextWidth
{
    /// <summary>The cells one character takes.</summary>
    public static int Of(Rune rune)
    {
        var v = rune.Value;
        if (v < 0x20 || v is >= 0x7F and < 0xA0)
            return 0;
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;
        if (v is 0x200B or 0x200C or 0x200D or 0xFEFF)
            return 0;
        return IsWide(v) ? 2 : 1;
    }

    static bool IsWide(int v) =>
        v is >= 0x1100 and <= 0x115F
        or >= 0x2E80 and <= 0x303E
        or >= 0x3041 and <= 0x33FF
        or >= 0x3400 and <= 0x4DBF
        or >= 0x4E00 and <= 0x9FFF
        or >= 0xA000 and <= 0xA4CF
        or >= 0xAC00 and <= 0xD7A3
        or >= 0xF900 and <= 0xFAFF
        or >= 0xFE30 and <= 0xFE4F
        or >= 0xFF00 and <= 0xFF60
        or >= 0xFFE0 and <= 0xFFE6
        or >= 0x1F300 and <= 0x1F64F
        or >= 0x1F680 and <= 0x1F6FF
        or >= 0x1F900 and <= 0x1FAFF
        or >= 0x20000 and <= 0x3FFFD;

    /// <summary>The cells a string takes, without its escape sequences.</summary>
    public static int Of(string text)
    {
        var width = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (EscapeLength(text, i) is > 0 and var skip)
            {
                i += skip;
                continue;
            }
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var used);
            width += Of(rune);
            i += Math.Max(1, used);
        }
        return width;
    }

    /// <summary>The length of the escape sequence (CSI or OSC) that starts at <paramref name="i"/>, or 0.</summary>
    public static int EscapeLength(string text, int i)
    {
        if (text[i] != '\x1b' || i + 1 >= text.Length)
            return 0;
        var next = text[i + 1];
        if (next == '[')
        {
            var j = i + 2;
            while (j < text.Length && text[j] is >= ' ' and <= '?')
                j++;
            return j < text.Length ? j - i + 1 : text.Length - i;
        }
        if (next == ']')
        {
            var j = i + 2;
            while (j < text.Length && text[j] != '\x07' && !(text[j] == '\x1b' && j + 1 < text.Length && text[j + 1] == '\\'))
                j++;
            return j >= text.Length ? text.Length - i : text[j] == '\x07' ? j - i + 1 : j - i + 2;
        }
        return 2;
    }

    /// <summary>Cuts <paramref name="text"/> to <paramref name="width"/> cells, adding … when it was longer. Escape sequences are kept.</summary>
    public static string Truncate(string text, int width, string ellipsis = "…")
    {
        if (width <= 0)
            return "";
        if (Of(text) <= width)
            return text;
        var room = width - Of(ellipsis);
        var sb = new StringBuilder();
        var used = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (EscapeLength(text, i) is > 0 and var skip)
            {
                sb.Append(text, i, skip);
                i += skip;
                continue;
            }
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var n);
            n = Math.Max(1, n);
            var w = Of(rune);
            if (used + w > room)
                break;
            sb.Append(text, i, n);
            used += w;
            i += n;
        }
        // Keep any combining marks that belong to the last character kept.
        while (i < text.Length && Rune.DecodeFromUtf16(text.AsSpan(i), out var mark, out var m) == System.Buffers.OperationStatus.Done && Of(mark) == 0 && text[i] != '\x1b')
        {
            sb.Append(text, i, m);
            i += m;
        }
        return sb.Append(ellipsis).Append(Ansi.Reset).ToString();
    }

    /// <summary>Pads <paramref name="text"/> with spaces to <paramref name="width"/> cells (cutting it when longer).</summary>
    public static string Pad(string text, int width)
    {
        var w = Of(text);
        if (w > width)
            return Truncate(text, width);
        return text + new string(' ', width - w);
    }

    /// <summary>
    /// Wraps <paramref name="text"/> (one paragraph, no line breaks) to <paramref name="width"/> cells at spaces, breaking words longer than a line.
    /// Colors and styles that are open at a break are closed at the end of the line and opened again on the next one.
    /// </summary>
    public static List<string> Wrap(string text, int width)
    {
        width = Math.Max(1, width);
        var lines = new List<string>();
        var line = new StringBuilder();
        var lineWidth = 0;
        var active = new StringBuilder();   // the style sequences in force, to carry over a break

        void Break()
        {
            var text = TrimEndSpaces(line.ToString());
            lines.Add(active.Length > 0 ? text + Ansi.Reset : text);
            line.Clear();
            line.Append(active);
            lineWidth = 0;
        }

        foreach (var token in Tokens(text))
        {
            if (token.IsEscape)
            {
                line.Append(token.Text);
                if (token.Text is "\x1b[0m" or "\x1b[m")
                    active.Clear();
                else if (token.Text.EndsWith('m'))
                    active.Append(token.Text);
                continue;
            }
            if (token.IsSpace)
            {
                if (lineWidth == 0 && lines.Count > 0)
                    continue; // no leading space on a wrapped line
                if (lineWidth + token.Width > width)
                {
                    Break();
                    continue;
                }
                line.Append(token.Text);
                lineWidth += token.Width;
                continue;
            }
            if (lineWidth + token.Width > width && lineWidth > 0)
                Break();
            if (token.Width <= width)
            {
                line.Append(token.Text);
                lineWidth += token.Width;
                continue;
            }
            // A word longer than the line: cut it into pieces.
            var i = 0;
            var word = token.Text;
            while (i < word.Length)
            {
                Rune.DecodeFromUtf16(word.AsSpan(i), out var rune, out var n);
                n = Math.Max(1, n);
                var w = Of(rune);
                if (lineWidth + w > width && lineWidth > 0)
                    Break();
                line.Append(word, i, n);
                lineWidth += w;
                i += n;
            }
        }
        if (line.Length > 0 || lines.Count == 0)
            lines.Add(TrimEndSpaces(line.ToString()));
        return lines;
    }

    static string TrimEndSpaces(string s)
    {
        var end = s.Length;
        while (end > 0 && s[end - 1] == ' ')
            end--;
        return s[..end];
    }

    readonly record struct Token(string Text, bool IsEscape, bool IsSpace, int Width);

    static IEnumerable<Token> Tokens(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (EscapeLength(text, i) is > 0 and var skip)
            {
                yield return new Token(text.Substring(i, skip), true, false, 0);
                i += skip;
                continue;
            }
            var start = i;
            var space = text[i] == ' ';
            var width = 0;
            while (i < text.Length && text[i] != '\x1b' && (text[i] == ' ') == space)
            {
                Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var n);
                n = Math.Max(1, n);
                width += Of(rune);
                i += n;
                // CJK text has no spaces: let it break after every wide character.
                if (!space && Of(rune) == 2)
                    break;
            }
            yield return new Token(text[start..i], false, space, width);
        }
    }
}
