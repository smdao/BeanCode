using System.Text.Json.Nodes;
using BeanCode.Sdk;

namespace BeanCode.Cli.Tui;

/// <summary>
/// How a tool call looks in the transcript: its title line (<c>● Update(src/app.ts)</c>) and the summary under it
/// (<c>⎿  Updated src/app.ts with 2 additions and 1 removal</c>, a diff, the first lines of a command's output…).
/// </summary>
internal sealed class ToolView(string workspace)
{
    public const string Bullet = "●";
    public const string Elbow = "⎿";

    /// <summary>The name shown for a tool and the argument text in its parentheses.</summary>
    public (string Name, string Args) Title(string tool, JsonObject input)
    {
        string S(string key) => input[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        switch (tool)
        {
            case "Read": return ("Read", Relative(S("file_path")));
            case "Write": return ("Write", Relative(S("file_path")));
            case "Edit": return ("Update", Relative(S("file_path")));
            case "run_shell_command": return ("Bash", OneLine(S("command")));
            case "Grep":
                return ("Search", Join(("pattern", Quote(S("pattern"))), ("path", Relative(S("path"))), ("glob", Quote(S("glob")))));
            case "Glob": return ("Search", Join(("pattern", Quote(S("pattern")))));
            case "search_files": return ("Search", Join(("query", Quote(S("query")))));
            case "WebFetch": return ("Fetch", S("url"));
            case "WebSearch": return ("Web Search", Quote(S("query")));
            case "Agent": return ("Task", S("description") is { Length: > 0 } d ? d : S("prompt"));
            case "TodoWrite": return ("Update Todos", "");
            case "ExitPlanMode": return ("Plan", "");
            case "AskUserQuestion": return ("Question", OneLine(S("question")));
            case "Skill": return ("Skill", S("name") is { Length: > 0 } n ? n : S("skill"));
        }
        if (tool.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var parts = tool.Split("__", 3);
            var name = parts.Length == 3 ? $"{parts[1]} - {parts[2]} (MCP)" : tool;
            return (name, Generic(input));
        }
        return (tool, Generic(input));
    }

    public string TitleLine(string tool, JsonObject input, int width)
    {
        var (name, args) = Title(tool, input);
        var text = Ansi.Bold(name) + (args.Length > 0 ? "(" + ConsoleText.Sanitize(args) + ")" : "");
        return TextWidth.Truncate(text, Math.Max(10, width));
    }

    static string Generic(JsonObject input)
    {
        var parts = new List<string>();
        foreach (var (key, value) in input)
        {
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? Quote(s) : value?.ToJsonString() ?? "null";
            parts.Add($"{key}: {OneLine(text)}");
            if (parts.Count == 3)
                break;
        }
        return string.Join(", ", parts);
    }

    static string Join(params (string Key, string Value)[] parts) =>
        string.Join(", ", parts.Where(p => p.Value.Length > 0 && p.Value != "\"\"").Select(p => $"{p.Key}: {p.Value}"));

    static string Quote(string s) => s.Length == 0 ? "" : "\"" + OneLine(s) + "\"";

    static string OneLine(string s)
    {
        var line = s.Replace("\r", "").Split('\n')[0];
        return s.Contains('\n') ? line + " …" : line;
    }

    public string Relative(string path)
    {
        if (path.Length == 0)
            return "";
        try
        {
            var full = Path.GetFullPath(path, workspace);
            var relative = Path.GetRelativePath(workspace, full);
            return relative.StartsWith("..", StringComparison.Ordinal) ? full : relative;
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    string Full(string path) => Path.GetFullPath(path, workspace);

    /// <summary>The lines under the title once the tool finished, each starting with the ⎿ elbow or its indent.</summary>
    public List<string> Summary(ToolResultBlock result, JsonObject? input, bool verbose, int width)
    {
        input ??= new JsonObject();
        string S(string key) => input[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        var inner = width - 5;

        if (result.Declined)
            return Elbowed([Ansi.Fg(Theme.Error, "User declined to run this tool")]);
        if (result.IsError)
        {
            var error = ConsoleText.Sanitize(result.Error ?? result.Content);
            var lines = error.Split('\n').Where(l => l.Trim().Length > 0).Take(verbose ? 20 : 3)
                .SelectMany(l => TextWidth.Wrap(Ansi.Fg(Theme.Error, l), inner)).ToList();
            if (lines.Count > 0)
                lines[0] = Ansi.Fg(Theme.Error, "Error: ") + lines[0];
            return Elbowed(lines);
        }

        switch (result.ToolName)
        {
            case "Read":
                var read = CountReadLines(S("file_path"), input);
                return Elbowed([$"Read {Ansi.Bold(read.ToString(System.Globalization.CultureInfo.InvariantCulture))} {(read == 1 ? "line" : "lines")}"
                    + (verbose ? "" : Ansi.Dim(" (ctrl+o to expand)"))], verbose ? Preview(result.Content, 40, inner) : null);
            case "Write":
                {
                    var content = S("content").Replace("\r\n", "\n");
                    var all = content.TrimEnd('\n').Split('\n');
                    var shown = verbose ? all.Length : Math.Min(all.Length, 10);
                    var rows = new List<string> { $"Wrote {Ansi.Bold(all.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))} {(all.Length == 1 ? "line" : "lines")} to {Ansi.Bold(Relative(S("file_path")))}" };
                    var numberWidth = shown.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
                    for (var i = 0; i < shown; i++)
                        rows.Add(Ansi.Dim((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(numberWidth)) + " " + TextWidth.Truncate(ConsoleText.Sanitize(all[i]).Replace("\t", "    "), inner - numberWidth - 1));
                    if (shown < all.Length)
                        rows.Add(Ansi.Dim($"… +{all.Length - shown} lines (ctrl+o to expand)"));
                    return Elbowed(rows);
                }
            case "Edit":
                {
                    var path = S("file_path");
                    var diff = Diff.Lines(S("old_string"), S("new_string"));
                    var added = diff.Count(d => d.Kind == DiffKind.Added);
                    var removed = diff.Count(d => d.Kind == DiffKind.Removed);
                    var first = Diff.FindLine(Full(path), S("new_string"));
                    var head = $"Updated {Ansi.Bold(Relative(path))} with {Ansi.Bold(added.ToString(System.Globalization.CultureInfo.InvariantCulture))} {(added == 1 ? "addition" : "additions")} and {Ansi.Bold(removed.ToString(System.Globalization.CultureInfo.InvariantCulture))} {(removed == 1 ? "removal" : "removals")}";
                    return Elbowed([head, .. Diff.Render(diff, first, inner, verbose ? int.MaxValue : 40)]);
                }
            case "run_shell_command":
                {
                    var output = StripShellFooter(result.Content);
                    if (output.Trim().Length == 0)
                        return Elbowed([Ansi.Dim("(No content)")]);
                    return Elbowed(Preview(output, verbose ? 60 : 3, inner, result.ResultLength > result.Content.Length));
                }
            case "TodoWrite":
            case "ExitPlanMode":
                return [];
            case "WebSearch":
                return Elbowed([$"Did 1 search in {FormatSeconds(result.Duration)}"]);
            case "WebFetch":
                return Elbowed([string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Received {result.ResultLength / 1024.0:0.#}KB") + (verbose ? "" : Ansi.Dim(" (ctrl+o to expand)"))], verbose ? Preview(result.Content, 20, inner) : null);
            case "Glob":
            case "Grep":
            case "search_files":
                {
                    var count = result.Content.Split('\n').Count(l => l.Trim().Length > 0);
                    var more = result.ResultLength > result.Content.Length;
                    var label = result.Content.Trim().Length == 0 || result.Content.StartsWith("No ", StringComparison.Ordinal) ? ConsoleText.FirstLine(result.Content, inner)
                        : $"Found {Ansi.Bold((more ? count + "+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture)))} {(count == 1 ? "result" : "results")}";
                    return Elbowed([label + (verbose ? "" : Ansi.Dim(" (ctrl+o to expand)"))], verbose ? Preview(result.Content, 30, inner) : null);
                }
            case "Agent":
                return Elbowed([$"Done ({FormatSeconds(result.Duration)})"], Preview(result.Content, verbose ? 30 : 2, inner));
        }
        return Elbowed(Preview(result.Content, verbose ? 30 : 3, inner, result.ResultLength > result.Content.Length));
    }

    static string FormatSeconds(TimeSpan t) => t.TotalSeconds.ToString(t.TotalSeconds < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + "s";

    // The shell tool appends its exit code and other facts after the output; the transcript shows the output only.
    static string StripShellFooter(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && (lines[^1].Trim().Length == 0 || lines[^1].StartsWith("Exit code:", StringComparison.Ordinal) || lines[^1].StartsWith("[exit", StringComparison.Ordinal)))
            lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines);
    }

    static List<string> Preview(string content, int maxLines, int width, bool truncated = false)
    {
        var all = ConsoleText.Sanitize(content).Replace("\t", "    ").TrimEnd('\n').Split('\n');
        var rows = all.Take(maxLines).Select(l => TextWidth.Truncate(l, width)).ToList();
        var hidden = all.Length - rows.Count;
        if (hidden > 0)
            rows.Add(Ansi.Dim($"… +{hidden} lines (ctrl+o to expand)"));
        else if (truncated)
            rows.Add(Ansi.Dim("… (ctrl+o to expand)"));
        return rows;
    }

    int CountReadLines(string path, JsonObject input)
    {
        try
        {
            var full = Full(path);
            if (!File.Exists(full) || new FileInfo(full).Length > 20_000_000)
                return 0;
            var total = File.ReadLines(full).Count();
            var offset = input["offset"] is JsonValue o && o.TryGetValue<int>(out var off) ? Math.Max(0, off - 1) : 0;
            var limit = input["limit"] is JsonValue l && l.TryGetValue<int>(out var lim) ? lim : int.MaxValue;
            return Math.Max(0, Math.Min(limit, total - offset));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>The first line gets "⎿  ", the others the same indent, so they line up under the tool's name.</summary>
    public static List<string> Elbowed(List<string> lines, List<string>? more = null)
    {
        var all = more is null ? lines : [.. lines, .. more];
        return all.Select((l, i) => (i == 0 ? "  " + Ansi.Dim(Elbow) + "  " : "     ") + l).ToList();
    }
}
