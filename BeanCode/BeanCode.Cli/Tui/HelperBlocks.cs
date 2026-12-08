using System.Globalization;
using BeanCode.Sdk;

namespace BeanCode.Cli.Tui;

/// <summary>
/// One block per helper agent: its name, its task, how many tools it ran and for how long. A running helper has a block in the live area; when it
/// finishes the block shrinks to one or two lines in the history, and Ctrl+O shows everything it did.
/// </summary>
internal sealed class HelperBlocks
{
    readonly Dictionary<string, HelperInfo> _helpers = [];
    readonly List<string> _order = [];

    /// <summary>The helpers that are working now.</summary>
    public IReadOnlyList<HelperInfo> Running => [.. _order.Select(id => _helpers[id]).Where(h => h.State == HelperState.Running)];

    /// <summary>Takes the newest state of a helper. True when this update is the one that finished it (or finished it again after SendMessage).</summary>
    public bool Update(HelperInfo info)
    {
        var finished = info.State != HelperState.Running && (!_helpers.TryGetValue(info.Id, out var before) || before.State == HelperState.Running);
        if (!_helpers.ContainsKey(info.Id))
            _order.Add(info.Id);
        _helpers[info.Id] = info;
        return finished;
    }

    public void Clear()
    {
        _helpers.Clear();
        _order.Clear();
    }

    /// <summary>The block of a helper that is working: its title, and under it the tool it runs and the count and time (with every tool it ran when <paramref name="detail"/>).</summary>
    public static List<string> RunningLines(HelperInfo helper, bool detail, int width)
    {
        var lines = new List<string> { Ansi.Fg(Theme.Secondary, ToolView.Bullet) + " " + Title(helper, width - 2) };
        var status = $"{Tools(helper.ToolCount)} · {Duration(helper.Elapsed)}";
        var current = helper.CurrentTool is { Length: > 0 } tool ? ConsoleText.FirstLine(tool, 200) : "Starting…";
        var rows = new List<string> { Ansi.Dim(TextWidth.Truncate(ConsoleText.Sanitize(current) + " (" + status + ")", width - 6)) };
        if (detail)
            rows.AddRange(helper.ToolLog.Select(t => Ansi.Dim("· " + TextWidth.Truncate(ConsoleText.Sanitize(t), width - 8))));
        lines.AddRange(ToolView.Elbowed(rows));
        return lines;
    }

    /// <summary>A finished helper: one line, plus one line of its answer; with <paramref name="detail"/> its tools and its whole summary.</summary>
    public static List<string> FinishedLines(HelperInfo helper, bool detail, int width)
    {
        var (mark, color) = helper.State switch
        {
            HelperState.Done => (ToolView.Bullet, Theme.Success),
            HelperState.Stopped => (ToolView.Bullet, Theme.Warning),
            _ => (ToolView.Bullet, Theme.Error),
        };
        var word = helper.State switch { HelperState.Done => "done", HelperState.Stopped => "stopped", _ => "failed" };
        var lines = new List<string> { Ansi.Fg(color, mark) + " " + Title(helper, width - 2) + Ansi.Dim($" — {word}, {Tools(helper.ToolCount)}, {Duration(helper.Elapsed)}") };
        var summary = ConsoleText.Sanitize(helper.Summary ?? "");
        if (!detail)
        {
            if (summary.Trim().Length > 0)
                lines.AddRange(ToolView.Elbowed([TextWidth.Truncate(ConsoleText.FirstLine(summary, 300), width - 6)]));
            return lines;
        }
        var rows = new List<string> { Ansi.Dim("Task: ") + TextWidth.Truncate(ConsoleText.Sanitize(helper.Task).ReplaceLineEndings(" "), width - 12) };
        rows.AddRange(helper.ToolLog.Select(t => Ansi.Dim("· " + TextWidth.Truncate(ConsoleText.Sanitize(t), width - 8))));
        rows.AddRange(summary.Split('\n').Where(l => l.Trim().Length > 0).SelectMany(l => TextWidth.Wrap(l, width - 6)));
        lines.AddRange(ToolView.Elbowed(rows));
        return lines;
    }

    static string Title(HelperInfo helper, int width)
    {
        var task = ConsoleText.Sanitize(helper.Task).ReplaceLineEndings(" ");
        return TextWidth.Truncate(Ansi.Bold(helper.Id) + Ansi.Dim($" ({helper.Type}) ") + task, Math.Max(10, width));
    }

    static string Tools(int count) => count == 1 ? "1 tool" : $"{count.ToString(CultureInfo.InvariantCulture)} tools";

    /// <summary>12s, 1m 05s.</summary>
    public static string Duration(TimeSpan time) =>
        time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes}m {time.Seconds:00}s" : $"{(int)time.TotalSeconds}s";
}
