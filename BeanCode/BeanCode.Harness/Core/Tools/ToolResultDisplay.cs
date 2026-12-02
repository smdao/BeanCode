namespace BeanCode.Harness.Core.Tools;

public enum TodoStatus
{
    [System.Text.Json.Serialization.JsonStringEnumMemberName("pending")] Pending,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("in_progress")] InProgress,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("completed")] Completed,
}

public sealed record TodoItem(string Id, string Content, TodoStatus Status, IReadOnlyList<string>? BlockedBy = null);

/// <summary>The user-facing diff of an edit (<c>FileDiff</c>, <c>tools/tools.ts:1040</c>).</summary>
public sealed record FileDiff
{
    public required string FileDiffText { get; init; }

    public required string FileName { get; init; }

    public string? FilePath { get; init; }

    public string? OriginalContent { get; init; }

    public required string NewContent { get; init; }
    // TODO(port): S-49 FileDiff.diffStat and the truncation-for-session fields — skipped because smart diffs and diff stats are not ported
}

/// <summary>
/// What a tool shows the user (<c>ToolResultDisplay</c>, <c>tools/tools.ts</c>). Only the three shapes
/// Phase 1 tools produce are ported.
/// </summary>
// TODO(port): S-81 ToolResultDisplay shapes other than text/diff/todo (shell, agent, advisor, MCP, ansi, terminal image, findings, plan, team) — skipped because the tools that produce them are not in Phase 1
public abstract record ToolResultDisplay
{
    public static implicit operator ToolResultDisplay(string text) => new TextDisplay(text);
}

public sealed record TextDisplay(string Text) : ToolResultDisplay;

public sealed record FileDiffDisplay(FileDiff Diff) : ToolResultDisplay;

public sealed record TodoDisplay(IReadOnlyList<TodoItem> Todos) : ToolResultDisplay;
