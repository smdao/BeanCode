using System.Globalization;

namespace BeanCode.Cli.Tui;

/// <summary>Boxes and other small pieces the views share.</summary>
internal static class Draw
{
    /// <summary>A rounded box <paramref name="width"/> cells wide around <paramref name="content"/> (each content line is padded or cut to fit).</summary>
    public static List<string> Box(IEnumerable<string> content, int width, Rgb border, bool round = true)
    {
        width = Math.Max(6, width);
        var inner = width - 4;
        var (tl, tr, bl, br) = round ? ('╭', '╮', '╰', '╯') : ('┌', '┐', '└', '┘');
        var lines = new List<string> { Ansi.Fg(border, tl + new string('─', width - 2) + tr) };
        foreach (var line in content)
            lines.Add(Ansi.Fg(border, "│") + " " + TextWidth.Pad(line, inner) + " " + Ansi.Fg(border, "│"));
        lines.Add(Ansi.Fg(border, bl + new string('─', width - 2) + br));
        return lines;
    }

    /// <summary>
    /// A panel as the current Claude Code draws its prompts: a dashed rule in <paramref name="color"/> across the width, then the content,
    /// indented one space, with no side borders.
    /// </summary>
    public static List<string> Panel(IEnumerable<string> content, int width, Rgb color)
    {
        var inner = Math.Max(4, width - 2);
        var lines = new List<string> { Ansi.Fg(color, new string('╌', Math.Max(4, width))) };
        foreach (var line in content)
            lines.AddRange((TextWidth.Of(line) <= inner ? [line] : TextWidth.Wrap(line, inner)).Select(l => " " + l));
        return lines;
    }

    /// <summary>Wraps plain text (which may hold line breaks) to <paramref name="width"/>.</summary>
    public static List<string> Paragraphs(string text, int width) =>
        ConsoleText.Sanitize(text).Replace("\t", "    ").Split('\n').SelectMany(l => TextWidth.Wrap(l, width)).ToList();

    public static string Count(int n, string one, string many) => n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

    public static string Tokens(long n) => n < 1000 ? n.ToString(CultureInfo.InvariantCulture) : (n / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k";

    public static string Ago(DateTimeOffset when)
    {
        var span = DateTimeOffset.Now - when;
        if (span.TotalMinutes < 1)
            return "just now";
        if (span.TotalHours < 1)
            return Count((int)span.TotalMinutes, "minute", "minutes") + " ago";
        if (span.TotalDays < 1)
            return Count((int)span.TotalHours, "hour", "hours") + " ago";
        return Count((int)span.TotalDays, "day", "days") + " ago";
    }
}

/// <summary>Something that takes the place of the input box until it is answered: a permission request, a question, a picker.</summary>
internal abstract class Dialog
{
    public abstract List<string> Render(int width);

    /// <summary>Handles a key; the dialog closes itself by completing its answer.</summary>
    public abstract void Handle(Key key);

    public abstract bool Done { get; }

    /// <summary>Esc or Ctrl+C: the answer that means "no".</summary>
    public abstract void Cancel();
}

/// <summary>
/// A numbered choice in a box, as Claude Code asks for permission: a title, what will happen, a question and options picked with the arrows
/// and Enter or with their number. Esc picks <see cref="_escapeIndex"/>.
/// </summary>
internal sealed class ChoiceDialog(string title, List<string> body, string question, IReadOnlyList<string> options, int escapeIndex, Rgb color) : Dialog
{
    readonly TaskCompletionSource<int> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _selected;

    public Task<int> Answer => _answer.Task;
    public override bool Done => _answer.Task.IsCompleted;

    public override List<string> Render(int width)
    {
        var content = new List<string> { Ansi.Bold(Ansi.Fg(color, title)) };
        if (body.Count > 0)
        {
            content.Add("");
            content.AddRange(body);
        }
        content.Add("");
        content.Add(question);
        for (var i = 0; i < options.Count; i++)
        {
            var label = $"{i + 1}. {options[i]}";
            content.Add(i == _selected ? Ansi.Fg(color, "❯ " + label) : "  " + label);
        }
        content.Add("");
        content.Add(Ansi.Dim("Enter to confirm · Esc to cancel"));
        return Draw.Panel(content, width, color);
    }

    public override void Handle(Key key)
    {
        switch (key.Kind)
        {
            case KeyKind.Up:
                _selected = (_selected + options.Count - 1) % options.Count;
                break;
            case KeyKind.Down:
            case KeyKind.Tab:
                _selected = (_selected + 1) % options.Count;
                break;
            case KeyKind.Enter:
                _answer.TrySetResult(_selected);
                break;
            case KeyKind.Escape:
                Cancel();
                break;
            case KeyKind.Char when int.TryParse(key.Text, out var n) && n >= 1 && n <= options.Count:
                _answer.TrySetResult(n - 1);
                break;
        }
    }

    public override void Cancel() => _answer.TrySetResult(escapeIndex);

    /// <summary>Answers "no" when the agent stopped asking (the query was cancelled).</summary>
    public void Abandon() => _answer.TrySetResult(-1);
}

/// <summary>AskUserQuestion: the question, its choices and a last row to type an answer of one's own.</summary>
internal sealed class QuestionDialog : Dialog
{
    readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly string _question;
    readonly IReadOnlyList<string> _choices;
    readonly PromptEditor _typed = new();
    int _selected;

    public QuestionDialog(string question, IReadOnlyList<string>? choices)
    {
        _question = question;
        _choices = choices ?? [];
    }

    public Task<string?> Answer => _answer.Task;
    public override bool Done => _answer.Task.IsCompleted;
    bool OnTyped => _selected == _choices.Count;

    public override List<string> Render(int width)
    {
        var inner = width - 4;
        var content = new List<string>();
        // The first line is the question; lines after it (a preview, for example) keep their own breaks.
        var questionLines = ConsoleText.Sanitize(_question).Split('\n');
        for (var l = 0; l < questionLines.Length; l++)
            content.AddRange(TextWidth.Wrap(l == 0 ? Ansi.Bold(questionLines[l]) : questionLines[l], inner));
        content.Add("");
        for (var i = 0; i < _choices.Count; i++)
        {
            var label = $"{i + 1}. {ConsoleText.Sanitize(_choices[i])}";
            content.AddRange(TextWidth.Wrap(i == _selected ? Ansi.Fg(Theme.Suggestion, "❯ " + label) : "  " + label, inner));
        }
        var number = $"{_choices.Count + 1}. ";
        var marker = OnTyped ? Ansi.Fg(Theme.Suggestion, "❯ " + number) : "  " + number;
        if (_typed.Text.Length == 0)
            content.Add(marker + (OnTyped ? Ansi.Inverse(" ") : "") + Ansi.Dim("Type something."));
        else
        {
            var rows = _typed.Render(inner - 5, OnTyped);
            content.Add(marker + rows[0]);
            content.AddRange(rows.Skip(1).Select(r => "     " + r));
        }
        content.Add("");
        content.Add(Ansi.Dim("Enter to select · ↑/↓ to navigate · Esc to cancel"));
        return Draw.Panel(content, width, Theme.Suggestion);
    }

    public override void Handle(Key key)
    {
        switch (key.Kind)
        {
            case KeyKind.Up:
                _selected = Math.Max(0, _selected - 1);
                return;
            case KeyKind.Down:
            case KeyKind.Tab:
                _selected = Math.Min(_choices.Count, _selected + 1);
                return;
            case KeyKind.Escape:
                Cancel();
                return;
            case KeyKind.Enter:
                if (!OnTyped)
                    _answer.TrySetResult(_choices[_selected]);
                else if (_typed.Text.Trim().Length > 0)
                    _answer.TrySetResult(_typed.Text.Trim());
                return;
        }
        if (key.Kind == KeyKind.Char && !OnTyped && int.TryParse(key.Text, out var n) && n >= 1 && n <= _choices.Count)
        {
            _answer.TrySetResult(_choices[n - 1]);
            return;
        }
        // Typing goes to the last row.
        if (key.Kind is KeyKind.Char or KeyKind.Paste)
        {
            _selected = _choices.Count;
            _typed.Insert(key.Text);
        }
        else if (OnTyped)
        {
            switch (key.Kind)
            {
                case KeyKind.Backspace: _typed.Backspace(); break;
                case KeyKind.Delete: _typed.Delete(); break;
                case KeyKind.Left: _typed.Left(); break;
                case KeyKind.Right: _typed.Right(); break;
                case KeyKind.NewLine: _typed.Insert("\n"); break;
                case KeyKind.CtrlU: _typed.KillToStart(); break;
                case KeyKind.CtrlW or KeyKind.DeleteWordBack: _typed.DeleteWordBack(); break;
            }
        }
    }

    public override void Cancel() => _answer.TrySetResult(null);
}

/// <summary>A scrolling list to pick from (saved conversations for /resume).</summary>
internal sealed class PickerDialog(string title, IReadOnlyList<(string Label, string Detail)> items, string hint = "Enter to resume · ↑/↓ to navigate · Esc to cancel", IReadOnlyList<string>? notes = null) : Dialog
{
    readonly TaskCompletionSource<int> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _selected;

    public Task<int> Answer => _answer.Task;
    public override bool Done => _answer.Task.IsCompleted;

    public override List<string> Render(int width)
    {
        var inner = width - 4;
        var content = new List<string> { Ansi.Bold(Ansi.Fg(Theme.Suggestion, title)), "" };
        const int Visible = 10;
        var first = Math.Clamp(_selected - Visible / 2, 0, Math.Max(0, items.Count - Visible));
        for (var i = first; i < Math.Min(items.Count, first + Visible); i++)
        {
            var (label, detail) = items[i];
            var row = (i == _selected ? "❯ " : "  ") + TextWidth.Pad(ConsoleText.Sanitize(detail), 34) + " " + ConsoleText.Sanitize(label);
            content.Add(i == _selected ? Ansi.Fg(Theme.Suggestion, TextWidth.Truncate(row, inner)) : TextWidth.Truncate(row, inner));
        }
        if (items.Count > Visible)
            content.Add(Ansi.Dim($"  {_selected + 1} of {items.Count}"));
        foreach (var note in notes ?? [])
            content.Add(Ansi.Fg(Theme.Warning, TextWidth.Truncate(ConsoleText.Sanitize(note), inner)));
        content.Add("");
        content.Add(Ansi.Dim(hint));
        return Draw.Panel(content, width, Theme.Suggestion);
    }

    public override void Handle(Key key)
    {
        switch (key.Kind)
        {
            case KeyKind.Up: _selected = Math.Max(0, _selected - 1); break;
            case KeyKind.Down: _selected = Math.Min(items.Count - 1, _selected + 1); break;
            case KeyKind.PageUp: _selected = Math.Max(0, _selected - 10); break;
            case KeyKind.PageDown: _selected = Math.Min(items.Count - 1, _selected + 10); break;
            case KeyKind.Enter: _answer.TrySetResult(_selected); break;
            case KeyKind.Escape: Cancel(); break;
        }
    }

    public override void Cancel() => _answer.TrySetResult(-1);
}

/// <summary>
/// The first question of a session in a folder not trusted yet, before anything in it is read: trust it, or exit. "No, exit" is first,
/// so pressing Enter without reading never grants access.
/// </summary>
internal sealed class TrustDialog(string folder, bool sessionOnly) : Dialog
{
    readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _selected;

    public Task<bool> Answer => _answer.Task;
    public override bool Done => _answer.Task.IsCompleted;

    public override List<string> Render(int width)
    {
        string[] options = ["No, exit", "Yes, I trust this folder"];
        var content = new List<string>
        {
            Ansi.Bold(Ansi.Fg(Theme.Warning, "Accessing workspace:")),
            "",
            Ansi.Bold(ConsoleText.Sanitize(folder)),
            "",
            "Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open source project, or work from your team.) If not, take a moment to review what's in this folder first.",
            "",
            "BeanCode will be able to read, edit, and run files here." + (sessionOnly ? " This is your home folder, so Yes lasts for this session only." : ""),
            "",
        };
        for (var i = 0; i < options.Length; i++)
            content.Add(i == _selected ? Ansi.Fg(Theme.Suggestion, "❯ " + options[i]) : "  " + options[i]);
        content.Add("");
        content.Add(Ansi.Dim("Enter to confirm · Esc to cancel"));
        return Draw.Panel(content, width, Theme.Warning);
    }

    public override void Handle(Key key)
    {
        switch (key.Kind)
        {
            case KeyKind.Up or KeyKind.Down or KeyKind.Tab or KeyKind.ShiftTab:
                _selected = 1 - _selected;
                break;
            case KeyKind.Enter:
                _answer.TrySetResult(_selected == 1);
                break;
            case KeyKind.Escape or KeyKind.CtrlD:
                Cancel();
                break;
            case KeyKind.Char when key.Text == "1":
                _answer.TrySetResult(false);
                break;
            case KeyKind.Char when key.Text == "2":
                _answer.TrySetResult(true);
                break;
        }
    }

    public override void Cancel() => _answer.TrySetResult(false);
}
