using System.Text;
using System.Text.RegularExpressions;

namespace BeanCode.Cli.Tui;

/// <summary>
/// Renders the assistant's markdown for the terminal: headings, emphasis, inline code, links, lists, quotes, rules, tables and fenced
/// code with light syntax colors. Code fences are not drawn; the code is shown as it is, colored. Text is wrapped to the given width.
/// </summary>
internal static partial class Markdown
{
    public static List<string> Render(string markdown, int width)
    {
        width = Math.Max(10, width);
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var output = new List<string>();
        var i = 0;
        var blankPending = false;

        void Blank()
        {
            if (output.Count > 0)
                blankPending = true;
        }

        void Emit(IEnumerable<string> rows)
        {
            if (blankPending)
            {
                output.Add("");
                blankPending = false;
            }
            output.AddRange(rows);
        }

        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            if (trimmed.Length == 0)
            {
                Blank();
                i++;
                continue;
            }

            // Fenced code
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                var fence = trimmed[..3];
                var language = trimmed[3..].Trim().ToLowerInvariant();
                var indent = line.Length - trimmed.Length;
                var code = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith(fence, StringComparison.Ordinal))
                {
                    var l = lines[i];
                    code.Add(l.Length >= indent && l[..indent].Trim().Length == 0 ? l[indent..] : l.TrimStart());
                    i++;
                }
                i++; // closing fence
                Emit(code.SelectMany(c => WrapCode(Highlight(ConsoleText.Sanitize(c).Replace("\t", "    "), language), width)));
                Blank();
                continue;
            }

            // Table
            if (trimmed.StartsWith('|') && i + 1 < lines.Length && TableSeparator().IsMatch(lines[i + 1].Trim()))
            {
                var rows = new List<string> { trimmed };
                i += 2;
                while (i < lines.Length && lines[i].TrimStart().StartsWith('|'))
                    rows.Add(lines[i++].Trim());
                Emit(Table(rows, width));
                Blank();
                continue;
            }

            // Heading
            var heading = HeadingPattern().Match(trimmed);
            if (heading.Success)
            {
                var level = heading.Groups[1].Value.Length;
                var text = Inline(heading.Groups[2].Value);
                text = level == 1 ? Ansi.Bold(Ansi.Italic(Ansi.Underline(text))) : Ansi.Bold(text);
                Emit(TextWidth.Wrap(text, width));
                Blank();
                i++;
                continue;
            }

            // Rule
            if (RulePattern().IsMatch(trimmed))
            {
                Emit([Ansi.Fg(Theme.Subtle, new string('─', Math.Min(width, 80)))]);
                i++;
                continue;
            }

            // Quote
            if (trimmed.StartsWith('>'))
            {
                var quote = new StringBuilder();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    quote.Append(lines[i].TrimStart().TrimStart('>').Trim()).Append(' ');
                    i++;
                }
                Emit(TextWidth.Wrap(Ansi.Italic(Inline(quote.ToString().Trim())), width - 2).Select(l => Ansi.Fg(Theme.Subtle, "▎ ") + Ansi.Fg(Theme.Secondary, l)));
                continue;
            }

            // List item
            var item = ListPattern().Match(line);
            if (item.Success)
            {
                var depth = item.Groups[1].Value.Replace("\t", "  ").Length / 2;
                var marker = item.Groups[2].Value;
                var body = new StringBuilder(item.Groups[3].Value);
                i++;
                // Continuation lines: indented text that is not a new item.
                while (i < lines.Length && lines[i].Length > 0 && char.IsWhiteSpace(lines[i][0]) && !ListPattern().IsMatch(lines[i]) && lines[i].Trim().Length > 0)
                    body.Append(' ').Append(lines[i++].Trim());
                var bullet = char.IsDigit(marker[0]) ? marker : "-";
                var task = TaskPattern().Match(body.ToString());
                string content;
                if (task.Success)
                {
                    var done = task.Groups[1].Value is "x" or "X";
                    bullet = done ? "☒" : "☐";
                    content = done ? Ansi.Strike(Ansi.Dim(Inline(task.Groups[2].Value))) : Inline(task.Groups[2].Value);
                }
                else
                {
                    content = Inline(body.ToString());
                }
                var prefix = new string(' ', depth * 2) + bullet + " ";
                var hang = new string(' ', TextWidth.Of(prefix));
                var wrapped = TextWidth.Wrap(content, width - TextWidth.Of(prefix));
                Emit(wrapped.Select((l, n) => (n == 0 ? prefix : hang) + l));
                continue;
            }

            // Paragraph: join lines until a blank line or another block.
            var paragraph = new StringBuilder(trimmed);
            i++;
            while (i < lines.Length && lines[i].Trim().Length > 0 && !StartsBlock(lines, i))
            {
                // A line ending in two spaces or a backslash is a hard break.
                if (lines[i - 1].EndsWith("  ", StringComparison.Ordinal) || lines[i - 1].EndsWith('\\'))
                {
                    Emit(TextWidth.Wrap(Inline(paragraph.ToString().TrimEnd('\\', ' ')), width));
                    paragraph.Clear().Append(lines[i].Trim());
                }
                else
                {
                    paragraph.Append(' ').Append(lines[i].Trim());
                }
                i++;
            }
            Emit(TextWidth.Wrap(Inline(paragraph.ToString()), width));
        }
        return output;
    }

    static bool StartsBlock(string[] lines, int i)
    {
        var t = lines[i].TrimStart();
        return t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal) || t.StartsWith('>') || t.StartsWith('|')
            || HeadingPattern().IsMatch(t) || RulePattern().IsMatch(t) || ListPattern().IsMatch(lines[i]);
    }

    /// <summary>Inline markdown: code spans, bold, italic, strikethrough, links. The text is sanitized first.</summary>
    public static string Inline(string text)
    {
        text = ConsoleText.Sanitize(text).Replace("\t", "    ");
        // Code spans first, so their content is left alone.
        var spans = new List<string>();
        text = CodeSpan().Replace(text, m =>
        {
            spans.Add(Ansi.Fg(Theme.InlineCode, m.Groups[1].Value));
            return $"\u0001{spans.Count - 1}\u0002";
        });
        text = BoldPattern().Replace(text, m => Ansi.Bold(m.Groups[2].Value));
        text = ItalicPattern().Replace(text, m => m.Groups[1].Value + Ansi.Italic(m.Groups[3].Value));
        text = StrikePattern().Replace(text, m => Ansi.Strike(m.Groups[1].Value));
        text = LinkPattern().Replace(text, m =>
            m.Groups[1].Value == m.Groups[2].Value ? Ansi.Fg(Theme.Suggestion, m.Groups[2].Value)
                : m.Groups[1].Value + " (" + Ansi.Fg(Theme.Suggestion, m.Groups[2].Value) + ")");
        return SpanToken().Replace(text, m => spans[int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]);
    }

    static IEnumerable<string> WrapCode(string line, int width) => TextWidth.Of(line) <= width ? [line] : TextWidth.Wrap(line, width);

    static List<string> Table(List<string> rows, int width)
    {
        static List<string> Cells(string row) =>
            [.. row.Trim().Trim('|').Split('|').Select(c => Inline(c.Trim()))];

        var header = Cells(rows[0]);
        var body = rows.Skip(1).Select(Cells).ToList();
        var columns = Math.Max(header.Count, body.Count == 0 ? 0 : body.Max(r => r.Count));
        var widths = new int[columns];
        foreach (var row in body.Prepend(header))
            for (var c = 0; c < row.Count; c++)
                widths[c] = Math.Max(widths[c], TextWidth.Of(row[c]));
        // Shrink the widest columns until the table fits.
        var budget = width - (3 * columns + 1);
        while (widths.Sum() > budget && widths.Max() > 3)
            widths[Array.IndexOf(widths, widths.Max())]--;

        string Border(char left, char mid, char right) =>
            Ansi.Fg(Theme.Subtle, left + string.Join(mid, widths.Select(w => new string('─', w + 2))) + right);

        string Row(List<string> cells, bool bold)
        {
            var sb = new StringBuilder(Ansi.Fg(Theme.Subtle, "│"));
            for (var c = 0; c < columns; c++)
            {
                var cell = c < cells.Count ? cells[c] : "";
                sb.Append(' ').Append(TextWidth.Pad(bold ? Ansi.Bold(cell) : cell, widths[c])).Append(' ').Append(Ansi.Fg(Theme.Subtle, "│"));
            }
            return sb.ToString();
        }

        var output = new List<string> { Border('┌', '┬', '┐'), Row(header, true), Border('├', '┼', '┤') };
        output.AddRange(body.Select(r => Row(r, false)));
        output.Add(Border('└', '┴', '┘'));
        return output;
    }

    static readonly HashSet<string> Keywords =
    [
        "abstract", "as", "async", "await", "break", "case", "catch", "class", "const", "continue", "def", "default", "delete", "do", "else", "elif",
        "enum", "export", "extends", "false", "finally", "fn", "for", "foreach", "from", "func", "function", "if", "impl", "import", "in", "interface",
        "internal", "is", "let", "match", "module", "mut", "namespace", "new", "nil", "None", "not", "null", "override", "package", "private",
        "protected", "public", "readonly", "record", "return", "sealed", "self", "static", "struct", "super", "switch", "this", "throw", "true",
        "True", "False", "try", "type", "typeof", "using", "var", "void", "while", "with", "yield", "pub", "use", "go", "defer", "lambda", "and", "or",
    ];

    /// <summary>A light highlighter that works for most languages: comments, strings, numbers, keywords and capitalized type names.</summary>
    static string Highlight(string line, string language)
    {
        if (Ansi.Mode == ColorMode.None)
            return line;
        if (language is "diff" or "patch")
        {
            return line.StartsWith('+') ? Ansi.Fg(Theme.Success, line)
                : line.StartsWith('-') ? Ansi.Fg(Theme.Error, line)
                : line.StartsWith("@@", StringComparison.Ordinal) ? Ansi.Fg(Theme.Suggestion, line) : line;
        }
        if (language is "" or "text" or "txt" or "plain" or "markdown" or "md")
            return line;
        var hashComments = language is "python" or "py" or "sh" or "bash" or "shell" or "zsh" or "ruby" or "rb" or "yaml" or "yml" or "toml" or "perl" or "r" or "dockerfile" or "makefile";
        var sb = new StringBuilder();
        var i = 0;
        while (i < line.Length)
        {
            var c = line[i];
            if ((c == '/' && i + 1 < line.Length && line[i + 1] == '/' && !hashComments) || (c == '#' && hashComments) || (c == '-' && i + 1 < line.Length && line[i + 1] == '-' && language is "sql" or "lua"))
            {
                sb.Append(Ansi.Fg(Theme.CodeComment, line[i..]));
                break;
            }
            if (c is '"' or '\'' or '`')
            {
                var j = i + 1;
                while (j < line.Length && line[j] != c)
                    j += line[j] == '\\' ? 2 : 1;
                j = Math.Min(j + 1, line.Length);
                sb.Append(Ansi.Fg(Theme.CodeString, line[i..j]));
                i = j;
                continue;
            }
            if (char.IsDigit(c) && (i == 0 || !char.IsLetterOrDigit(line[i - 1]) && line[i - 1] != '_'))
            {
                var j = i;
                while (j < line.Length && (char.IsLetterOrDigit(line[j]) || line[j] is '.' or '_'))
                    j++;
                sb.Append(Ansi.Fg(Theme.CodeNumber, line[i..j]));
                i = j;
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                var j = i;
                while (j < line.Length && (char.IsLetterOrDigit(line[j]) || line[j] == '_'))
                    j++;
                var word = line[i..j];
                sb.Append(Keywords.Contains(word) ? Ansi.Fg(Theme.CodeKeyword, word)
                    : char.IsUpper(word[0]) && word.Length > 1 ? Ansi.Fg(Theme.CodeType, word) : word);
                i = j;
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*\s*$")]
    private static partial Regex HeadingPattern();

    [GeneratedRegex(@"^(?:-{3,}|\*{3,}|_{3,})\s*$")]
    private static partial Regex RulePattern();

    [GeneratedRegex(@"^(\s*)([-*+]|\d{1,3}[.)])\s+(.*)$")]
    private static partial Regex ListPattern();

    [GeneratedRegex(@"^\[([ xX])\]\s+(.*)$")]
    private static partial Regex TaskPattern();

    [GeneratedRegex(@"^\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?$")]
    private static partial Regex TableSeparator();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"(\*\*|__)(?=\S)(.+?)(?<=\S)\1")]
    private static partial Regex BoldPattern();

    [GeneratedRegex(@"(^|[^\w*])([*_])(?=\S)([^*_]+?)(?<=\S)\2(?!\w)")]
    private static partial Regex ItalicPattern();

    [GeneratedRegex(@"~~(?=\S)(.+?)(?<=\S)~~")]
    private static partial Regex StrikePattern();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex LinkPattern();

    [GeneratedRegex("\u0001(\\d+)\u0002")]
    private static partial Regex SpanToken();
}
