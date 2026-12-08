using System.Text;

namespace BeanCode.Cli.Tui;

/// <summary>
/// Draws the way Ink does: finished output is printed once and scrolls up into the terminal's history like any program's output, and
/// a live region at the bottom (the answer being written, running tools, the spinner, the input box) is erased and drawn again on
/// each change. Each frame is written in one piece inside a synchronized update, so the terminal never shows half of it.
/// </summary>
internal sealed class Screen(ITerminal terminal)
{
    // Width in cells of each live line last drawn, to know how many rows they take now (a narrower window wraps them).
    List<int> _drawn = [];
    List<string> _live = [];
    readonly List<string> _static = [];

    public int Width => Math.Max(20, terminal.Width);
    public int Height => Math.Max(6, terminal.Height);

    /// <summary>Queues finished lines; they are printed above the live region on the next <see cref="Render"/>.</summary>
    public void Print(IEnumerable<string> lines) => _static.AddRange(lines);

    /// <summary>Whether finished lines are waiting to be printed.</summary>
    public bool HasQueued => _static.Count > 0;

    /// <summary>Queues finished lines ahead of those already waiting.</summary>
    public void PrintFirst(IEnumerable<string> lines) => _static.InsertRange(0, lines);

    /// <summary>Sets the live region drawn by the next <see cref="Render"/>.</summary>
    public void SetLive(List<string> lines) => _live = lines;

    /// <summary>Erases the live region, prints what was queued, and draws the live region again.</summary>
    public void Render()
    {
        var width = Width;
        var sb = new StringBuilder("\x1b[?2026h");
        Erase(sb, width);

        foreach (var line in _static)
            sb.Append(line).Append(Ansi.Reset).Append("\x1b[K\r\n");
        _static.Clear();

        // Keep the live region inside the window: rows above the top cannot be erased later.
        var live = _live.Select(l => TextWidth.Truncate(l, width - 1)).ToList();
        var max = Height - 1;
        if (live.Count > max)
            live = live.Skip(live.Count - max).ToList();
        for (var i = 0; i < live.Count; i++)
        {
            sb.Append(live[i]).Append(Ansi.Reset).Append("\x1b[K");
            if (i < live.Count - 1)
                sb.Append("\r\n");
        }
        _drawn = live.Select(TextWidth.Of).ToList();
        sb.Append("\x1b[?2026l");
        terminal.Write(sb.ToString());
    }

    /// <summary>Moves to the first row of the live region and clears from there down.</summary>
    void Erase(StringBuilder sb, int width)
    {
        if (_drawn.Count == 0)
        {
            sb.Append('\r');
            return;
        }
        var rows = _drawn.Sum(w => Math.Max(1, (w + width - 1) / width));
        sb.Append('\r');
        if (rows > 1)
            sb.Append("\x1b[").Append(rows - 1).Append('A');
        sb.Append("\x1b[J");
    }

    /// <summary>Clears the whole window and its history (Ctrl+L, /clear); the live region is drawn again at the top.</summary>
    public void Clear()
    {
        terminal.Write("\x1b[2J\x1b[3J\x1b[H");
        _drawn = [];
    }

    /// <summary>Leaves the live region on screen and moves below it, so the shell prompt starts on a fresh line.</summary>
    public void Close(IEnumerable<string>? finalLines = null)
    {
        var sb = new StringBuilder();
        Erase(sb, Width);
        foreach (var line in _static.Concat(finalLines ?? []))
            sb.Append(line).Append(Ansi.Reset).Append("\x1b[K\r\n");
        _static.Clear();
        _drawn = [];
        terminal.Write(sb.ToString());
    }
}
