using System.Globalization;
using BeanCode.Sdk;

namespace BeanCode.Cli.Tui;

/// <summary>
/// One block per linked session: its name, its status and the first line of its last report. A session that is queued, working or waiting for you has a block in the live area, above
/// the input; when it ends, the block shrinks to one or two lines in the history.
/// </summary>
internal sealed class SessionBlocks
{
    readonly Dictionary<string, LinkedSessionInfo> _sessions = [];
    readonly List<string> _order = [];

    static bool IsLive(SessionStatus status) => status is SessionStatus.Queued or SessionStatus.Running or SessionStatus.WaitingUser;

    /// <summary>The sessions that are queued, working or waiting for you.</summary>
    public IReadOnlyList<LinkedSessionInfo> Live => [.. _order.Select(name => _sessions[name]).Where(s => IsLive(s.Status))];

    /// <summary>Takes the newest state of a session. True when this update is the one that ended its turn (it then goes to the history).</summary>
    public bool Update(LinkedSessionInfo info)
    {
        var ended = !IsLive(info.Status) && (!_sessions.TryGetValue(info.SessionId, out var before) || IsLive(before.Status));
        if (!_sessions.ContainsKey(info.SessionId))
            _order.Add(info.SessionId);
        _sessions[info.SessionId] = info;
        return ended;
    }

    public void Clear()
    {
        _sessions.Clear();
        _order.Clear();
    }

    /// <summary>The block of a session that is not finished: its title, and under it where it is.</summary>
    public static List<string> LiveLines(LinkedSessionInfo session, int width)
    {
        var lines = new List<string> { Ansi.Fg(Theme.Secondary, ToolView.Bullet) + " " + Title(session, width - 2) };
        var row = session.Status switch
        {
            SessionStatus.WaitingUser => Ansi.Fg(Theme.Warning, "Waiting for you"),
            SessionStatus.Queued => Ansi.Dim("Waiting for a free place…"),
            _ => Ansi.Dim(session.LastReport is { Length: > 0 } report ? TextWidth.Truncate(ConsoleText.FirstLine(ConsoleText.Sanitize(report), 200), width - 6) : "Working…"),
        };
        lines.AddRange(ToolView.Elbowed([row]));
        return lines;
    }

    /// <summary>A session that ended its turn: one line, plus one line of its report.</summary>
    public static List<string> FinishedLines(LinkedSessionInfo session, int width)
    {
        var (word, color) = session.Status switch
        {
            SessionStatus.Idle => ("done", Theme.Success),
            SessionStatus.Stopped => ("stopped", Theme.Warning),
            _ => ("failed", Theme.Error),
        };
        var cost = session.Cost is { } usd ? $", ${usd.ToString("0.0000", CultureInfo.InvariantCulture)}" : "";
        var lines = new List<string> { Ansi.Fg(color, ToolView.Bullet) + " " + Title(session, width - 2) + Ansi.Dim($" — {word}{cost}") };
        if (session.LastReport is { Length: > 0 } report)
            lines.AddRange(ToolView.Elbowed([TextWidth.Truncate(ConsoleText.FirstLine(ConsoleText.Sanitize(report), 300), width - 6)]));
        return lines;
    }

    static string Title(LinkedSessionInfo session, int width)
    {
        var title = session.Title is { Length: > 0 } text ? " " + ConsoleText.Sanitize(text).ReplaceLineEndings(" ") : "";
        return TextWidth.Truncate(Ansi.Dim("session ") + Ansi.Bold(session.Name) + Ansi.Dim(title), Math.Max(10, width));
    }
}
