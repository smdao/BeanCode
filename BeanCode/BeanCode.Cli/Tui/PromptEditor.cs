using System.Globalization;
using System.Text;

namespace BeanCode.Cli.Tui;

/// <summary>
/// The text of the input box and its cursor: typing, pasting, line breaks, moving by character, word and line, deleting, and the history
/// of earlier prompts (Up on the first line, Down on the last). The cursor moves over whole characters, so a Vietnamese letter with a
/// combining tone mark or an emoji is never split.
/// </summary>
internal sealed class PromptEditor
{
    readonly List<string> _history;
    int _historyIndex;   // == _history.Count when not browsing
    string _draft = "";  // what was typed before browsing the history

    public PromptEditor(List<string>? history = null)
    {
        _history = history ?? [];
        _historyIndex = _history.Count;
    }

    public string Text { get; private set; } = "";
    public int Cursor { get; private set; }

    public IReadOnlyList<string> History => _history;

    public void Set(string text, int? cursor = null)
    {
        Text = text;
        Cursor = Math.Clamp(cursor ?? text.Length, 0, text.Length);
    }

    public void Clear()
    {
        Set("");
        _historyIndex = _history.Count;
    }

    public void Insert(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ");
        Text = Text[..Cursor] + text + Text[Cursor..];
        Cursor += text.Length;
    }

    public void Backspace()
    {
        if (Cursor == 0)
            return;
        var start = PreviousBoundary(Cursor);
        Text = Text[..start] + Text[Cursor..];
        Cursor = start;
    }

    public void Delete()
    {
        if (Cursor >= Text.Length)
            return;
        var end = NextBoundary(Cursor);
        Text = Text[..Cursor] + Text[end..];
    }

    public void Left() => Cursor = PreviousBoundary(Cursor);
    public void Right() => Cursor = NextBoundary(Cursor);

    public void Home() => Cursor = LineStart(Cursor);

    public void End()
    {
        var end = Text.IndexOf('\n', Cursor);
        Cursor = end < 0 ? Text.Length : end;
    }

    public void WordLeft()
    {
        var i = Cursor;
        while (i > 0 && char.IsWhiteSpace(Text[i - 1]))
            i--;
        while (i > 0 && !char.IsWhiteSpace(Text[i - 1]))
            i--;
        Cursor = i;
    }

    public void WordRight()
    {
        var i = Cursor;
        while (i < Text.Length && char.IsWhiteSpace(Text[i]))
            i++;
        while (i < Text.Length && !char.IsWhiteSpace(Text[i]))
            i++;
        Cursor = i;
    }

    public void DeleteWordBack()
    {
        var end = Cursor;
        WordLeft();
        Text = Text[..Cursor] + Text[end..];
    }

    /// <summary>Ctrl+K: delete to the end of the line.</summary>
    public void KillToEnd()
    {
        var end = Text.IndexOf('\n', Cursor);
        end = end < 0 ? Text.Length : end == Cursor ? end + 1 : end;
        Text = Text[..Cursor] + Text[Math.Min(end, Text.Length)..];
    }

    /// <summary>Ctrl+U: delete to the start of the line.</summary>
    public void KillToStart()
    {
        var start = LineStart(Cursor);
        Text = Text[..start] + Text[Cursor..];
        Cursor = start;
    }

    /// <summary>Moves up a line; false when the cursor is already on the first line.</summary>
    public bool Up()
    {
        var start = LineStart(Cursor);
        if (start == 0)
            return false;
        var column = Cursor - start;
        var previousStart = LineStart(start - 1);
        Cursor = Math.Min(previousStart + column, start - 1);
        return true;
    }

    /// <summary>Moves down a line; false when the cursor is already on the last line.</summary>
    public bool Down()
    {
        var end = Text.IndexOf('\n', Cursor);
        if (end < 0)
            return false;
        var column = Cursor - LineStart(Cursor);
        var nextEnd = Text.IndexOf('\n', end + 1);
        nextEnd = nextEnd < 0 ? Text.Length : nextEnd;
        Cursor = Math.Min(end + 1 + column, nextEnd);
        return true;
    }

    public bool HistoryPrevious()
    {
        if (_historyIndex == 0)
            return false;
        if (_historyIndex == _history.Count)
            _draft = Text;
        _historyIndex--;
        Set(_history[_historyIndex], _history[_historyIndex].Length);
        return true;
    }

    public bool HistoryNext()
    {
        if (_historyIndex >= _history.Count)
            return false;
        _historyIndex++;
        Set(_historyIndex == _history.Count ? _draft : _history[_historyIndex]);
        return true;
    }

    public void Remember(string text)
    {
        if (text.Trim().Length > 0 && (_history.Count == 0 || _history[^1] != text))
            _history.Add(text);
        _historyIndex = _history.Count;
        _draft = "";
    }

    /// <summary>The word the cursor is in (from the last space before it), used for @ file suggestions.</summary>
    public (int Start, string Word) CurrentWord()
    {
        var start = Cursor;
        while (start > 0 && !char.IsWhiteSpace(Text[start - 1]))
            start--;
        return (start, Text[start..Cursor]);
    }

    public void ReplaceRange(int start, int end, string replacement)
    {
        Text = Text[..start] + replacement + Text[end..];
        Cursor = start + replacement.Length;
    }

    int LineStart(int index)
    {
        var nl = index > 0 ? Text.LastIndexOf('\n', index - 1) : -1;
        return nl + 1;
    }

    int PreviousBoundary(int index)
    {
        if (index <= 0)
            return 0;
        var starts = StringInfo.ParseCombiningCharacters(Text);
        var previous = 0;
        foreach (var s in starts)
        {
            if (s >= index)
                break;
            previous = s;
        }
        return previous;
    }

    int NextBoundary(int index)
    {
        if (index >= Text.Length)
            return Text.Length;
        foreach (var s in StringInfo.ParseCombiningCharacters(Text))
            if (s > index)
                return s;
        return Text.Length;
    }

    /// <summary>
    /// The text as lines for a box <paramref name="width"/> cells wide, with the cursor drawn as an inverted cell
    /// (the real cursor is hidden while the interface runs).
    /// </summary>
    public List<string> Render(int width, bool showCursor)
    {
        width = Math.Max(4, width);
        var lines = new List<string>();
        var logical = Text.Split('\n');
        var offset = 0;
        foreach (var line in logical)
        {
            var cursorHere = showCursor && Cursor >= offset && Cursor <= offset + line.Length;
            var column = Cursor - offset;
            lines.AddRange(WrapWithCursor(ConsoleText.Sanitize(line), cursorHere ? column : -1, width));
            offset += line.Length + 1;
        }
        return lines;
    }

    static List<string> WrapWithCursor(string line, int cursor, int width)
    {
        var rows = new List<string>();
        var sb = new StringBuilder();
        var used = 0;
        var elements = StringInfo.GetTextElementEnumerator(line);
        var placed = false;
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var at = elements.ElementIndex;
            var w = Math.Max(TextWidth.Of(element), element.Length > 0 ? 1 : 0);
            if (used + w > width)
            {
                rows.Add(sb.ToString());
                sb.Clear();
                used = 0;
            }
            if (at == cursor)
            {
                sb.Append(Ansi.Inverse(element));
                placed = true;
            }
            else
            {
                sb.Append(element);
            }
            used += w;
        }
        if (cursor >= 0 && !placed)
        {
            if (used + 1 > width)
            {
                rows.Add(sb.ToString());
                sb.Clear();
            }
            sb.Append(Ansi.Inverse(" "));
        }
        rows.Add(sb.ToString());
        return rows;
    }
}
