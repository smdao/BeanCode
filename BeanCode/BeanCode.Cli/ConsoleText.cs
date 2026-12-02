using System.Text;

namespace BeanCode.Cli;

/// <summary>Cleans text that came from the model or from a tool before it reaches a terminal.</summary>
internal static class ConsoleText
{
    /// <summary>
    /// Drops the control characters a terminal would act on (ESC and the sequences it starts, a lone carriage return that overwrites
    /// the line, BEL, backspace, the C1 range) and keeps newlines and tabs. Text the model wrote must not be able to redraw the screen.
    /// </summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        StringBuilder? builder = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var keep = c is '\n' or '\t' || !(c < 0x20 || c == 0x7f || (c >= 0x80 && c <= 0x9f));
            if (keep)
            {
                builder?.Append(c);
                continue;
            }

            builder ??= new StringBuilder(text.Length).Append(text, 0, i);
        }

        return builder?.ToString() ?? text;
    }

    /// <summary>
    /// The first line of <paramref name="text"/>, revealed (<see cref="Reveal"/>: nothing invisible or reordering reaches the terminal, fix round 4, DEV-C101) and cut
    /// to <paramref name="max"/> characters with an ellipsis; the cut never splits a <c>&lt;U+XXXX&gt;</c> code.
    /// </summary>
    public static string FirstLine(string? text, int max)
    {
        var clean = Reveal(text, keepLineBreaks: true).TrimStart('\n');
        var newline = clean.IndexOf('\n');
        var line = (newline >= 0 ? clean[..newline] : clean).TrimEnd();
        return Cut(line, max);
    }

    /// <summary>
    /// Model or tool text for a trace line on stderr (fix round 4, tester V3-05, reviewer R-17, DEV-C101): the same <see cref="Reveal"/> as the approval prompt, line
    /// breaks and tabs kept. Under YOLO, AUTO_EDIT or an allow rule nothing is asked, so this line is the only record of what the model did.
    /// </summary>
    public static string Trace(string? text) => Reveal(text, keepLineBreaks: true);

    /// <summary>One revealed line of at most <paramref name="max"/> characters (an ellipsis marks the cut, which never splits a code); line breaks are shown as <c>&lt;U+000A&gt;</c>.</summary>
    public static string TraceLine(string? text, int max) => Cut(Reveal(text, keepLineBreaks: false), max);

    /// <summary>
    /// For text a person must JUDGE (the approval prompt, fix round 2, reviewer R-06, DEV-C92): nothing that changes how the text looks or what it means may be
    /// invisible. Every control character (except, when <paramref name="keepLineBreaks"/>, <c>\n</c> and <c>\t</c>), every Unicode format character (bidi
    /// overrides and isolates, zero-width characters, the BOM, tag characters), every line or paragraph separator, every space that is not U+0020 (U+00A0,
    /// U+2003, U+3000 ...) and every lone surrogate is shown as <c>&lt;U+00A0&gt;</c>. Ordinary text, including accented letters and emoji, is unchanged.
    /// </summary>
    public static string Reveal(string? text, bool keepLineBreaks)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        StringBuilder? builder = null;
        for (var i = 0; i < text.Length;)
        {
            var width = 1;
            int value = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                value = char.ConvertToUtf32(text[i], text[i + 1]);
                width = 2;
            }

            if (NeedsReveal(value, keepLineBreaks))
            {
                builder ??= new StringBuilder(text.Length + 16).Append(text, 0, i);
                builder.Append("<U+").Append(value.ToString("X4", System.Globalization.CultureInfo.InvariantCulture)).Append('>');
            }
            else
            {
                builder?.Append(text, i, width);
            }

            i += width;
        }

        return builder?.ToString() ?? text;
    }

    private static bool NeedsReveal(int value, bool keepLineBreaks)
    {
        if (value is '\n' or '\t')
        {
            return !keepLineBreaks;
        }

        if (value == ' ')
        {
            return false;
        }

        if (value is >= 0xD800 and <= 0xDFFF)
        {
            return true; // a lone surrogate
        }

        // letters and marks that render as nothing (fix round 4, reviewer R-17, tester V3-05): the Hangul fillers, the combining grapheme joiner, the variation
        // selectors, the Khmer inherent vowels, the Mongolian free variation selectors, the braille blank, the object replacement character
        if (value is 0x034F or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x17B4 or 0x17B5 or 0x2800 or 0xFFFC
            or (>= 0x180B and <= 0x180D) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF))
        {
            return true;
        }

        return System.Text.Rune.GetUnicodeCategory(new System.Text.Rune(value)) is System.Globalization.UnicodeCategory.Control
            or System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator
            or System.Globalization.UnicodeCategory.SpaceSeparator
            or System.Globalization.UnicodeCategory.PrivateUse
            or System.Globalization.UnicodeCategory.OtherNotAssigned;
    }

    /// <summary>
    /// The largest <c>cut</c> not above <paramref name="cut"/> that does not leave half of a <c>&lt;U+XXXX&gt;</c> code (not even its first one or two characters,
    /// <c>&lt;</c> or <c>&lt;U</c>) and not half of a surrogate pair in the first <c>cut</c> characters of <paramref name="shown"/> (fix round 5, reviewer R-21).
    /// </summary>
    private static int CutBoundary(string shown, int cut)
    {
        if (cut <= 0 || cut >= shown.Length)
        {
            return Math.Clamp(cut, 0, shown.Length);
        }

        // the longest code is <U+10FFFF>, ten characters: one that starts before the cut and ends at or after it can only start in the nine characters before the cut
        for (var start = cut - 1; start >= 0 && start >= cut - 9; start--)
        {
            if (shown[start] == '<' && string.CompareOrdinal(shown, start, "<U+", 0, 3) == 0)
            {
                if (shown.IndexOf('>', start) >= cut)
                {
                    return start; // the code would straddle the cut: leave it out whole
                }

                break;
            }
        }

        return char.IsHighSurrogate(shown[cut - 1]) && char.IsLowSurrogate(shown[cut]) ? cut - 1 : cut;
    }

    /// <summary>One line for a person to judge: <see cref="Reveal"/> with line breaks shown too, cut to <paramref name="max"/> characters with the total length named.</summary>
    public static string DisplayLine(string? text, int max)
    {
        var shown = Reveal(text, keepLineBreaks: false);
        if (shown.Length <= max)
        {
            return shown;
        }

        var cutAt = CutBoundary(shown, Math.Max(0, max - 1));
        return shown[..cutAt] + $"… ({shown.Length} characters in total)";
    }

    /// <summary>
    /// A block of text (a shell command, an info prompt) for a person to judge, in a fixed amount of screen: <see cref="Reveal"/>, runs of blank lines collapsed
    /// to one, at most <paramref name="maxLines"/> lines and <paramref name="maxChars"/> characters, and — whenever something was left out or collapsed — a last
    /// line that says how much (<c>... N more lines not shown, M characters in total</c>), so a command cannot push its own tail or the question off the screen
    /// without that being said. The text is never silently shortened.
    /// </summary>
    public static string DisplayBlock(string? text, int maxLines, int maxChars)
    {
        var revealed = Reveal(text, keepLineBreaks: true); // a carriage return is already shown as <U+000D>
        var lines = revealed.Split('\n');

        var kept = new List<string>(Math.Min(lines.Length, maxLines + 1));
        var collapsed = 0;
        var previousBlank = false;
        foreach (var line in lines)
        {
            var blank = line.Trim(' ', '\t').Length == 0;
            if (blank && previousBlank)
            {
                collapsed++;
                continue;
            }

            kept.Add(line);
            previousBlank = blank;
        }

        var shown = new List<string>();
        var characters = 0;
        var cutInsideLine = false;
        foreach (var line in kept)
        {
            if (shown.Count >= maxLines || characters >= maxChars)
            {
                break;
            }

            var room = maxChars - characters;
            if (line.Length > room)
            {
                shown.Add(line[..room]);
                characters += room;
                cutInsideLine = true;
                break;
            }

            shown.Add(line);
            characters += line.Length + 1;
        }

        var hiddenLines = kept.Count - shown.Count; // lines not shown at all
        if (hiddenLines == 0 && !cutInsideLine && collapsed == 0)
        {
            return string.Join('\n', shown);
        }

        var parts = new List<string>();
        if (hiddenLines > 0)
        {
            parts.Add($"{hiddenLines} more line{(hiddenLines == 1 ? string.Empty : "s")} not shown");
        }

        if (cutInsideLine)
        {
            parts.Add($"line {shown.Count} cut short");
        }

        if (collapsed > 0)
        {
            parts.Add($"{collapsed} blank line{(collapsed == 1 ? string.Empty : "s")} collapsed");
        }

        parts.Add($"{text!.Length} characters in total");
        shown.Add("... " + string.Join(", ", parts));
        return string.Join('\n', shown);
    }

    /// <summary>
    /// One line of a diff for a person to judge (fix round 3, tester V2-02 and V2-03, DEV-C97): <see cref="Reveal"/> (tabs stay; bidi and zero-width characters,
    /// non-ASCII blanks and controls become <c>&lt;U+XXXX&gt;</c>, so the displayed code is the stored code), one trailing carriage return of a CRLF file dropped, and
    /// cut at <paramref name="maxChars"/> characters with <c>... [N more characters]</c> so a single 100 KB line cannot flood the terminal. The cut never splits an escape.
    /// </summary>
    public static string DisplayDiffLine(string? line, int maxChars)
    {
        var shown = Reveal((line ?? string.Empty).TrimEnd('\r'), keepLineBreaks: true);
        if (shown.Length <= maxChars)
        {
            return shown;
        }

        var cut = CutBoundary(shown, maxChars); // do not leave half of an escape on the screen
        return shown[..cut] + $"... [{shown.Length - cut} more characters]";
    }

    public static string Cut(string text, int max) => text.Length <= max ? text : text[..CutBoundary(text, Math.Max(0, max - 1))] + "…";
}
