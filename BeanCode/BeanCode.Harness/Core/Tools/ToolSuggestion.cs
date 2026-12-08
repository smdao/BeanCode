using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// The "did you mean" helper for an unknown tool name (<c>getToolSuggestion</c> and the standard part of
/// <c>getToolNotFoundMessage</c>, <c>core/coreToolScheduler.ts:2872-3013</c>, plan D-06). It lives next to the scheduler's needs,
/// not in the registry: the registry only looks names up.
/// </summary>
public static class ToolSuggestion
{
    /// <summary>The number of names suggested by default.</summary>
    public const int DefaultTopN = 3;

    /// <summary>
    /// Suggests up to <paramref name="topN"/> of <paramref name="registeredToolNames"/> closest to
    /// <paramref name="unknownToolName"/> by Levenshtein distance; a registered name that is a PREFIX of the unknown name sorts
    /// first (<c>edit_file_path</c> suggests <c>edit</c>). The result starts with a space, ready to append to a message:
    /// <c> Did you mean "a"?</c> for one name, <c> Did you mean one of: "a", "b"?</c> for several, and is empty when there is
    /// no registered tool.
    /// </summary>
    public static string GetToolSuggestion(string unknownToolName, IEnumerable<string> registeredToolNames, int topN = DefaultTopN)
    {
        ArgumentNullException.ThrowIfNull(unknownToolName);
        ArgumentNullException.ThrowIfNull(registeredToolNames);

        // A stable sort by (is-a-prefix first, distance) — the upstream comparator on a stable array sort.
        var top = registeredToolNames
            .Select(name => (Name: name, Distance: Levenshtein.Distance(unknownToolName, name)))
            .OrderBy(match => unknownToolName.StartsWith(match.Name, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(match => match.Distance)
            .Take(Math.Max(0, topN))
            .ToList();

        if (top.Count == 0)
        {
            return string.Empty;
        }

        var suggested = string.Join(", ", top.Select(match => $"\"{match.Name}\""));
        return top.Count > 1 ? $" Did you mean one of: {suggested}?" : $" Did you mean {suggested}?";
    }

    /// <summary>
    /// The model-facing message for an unknown tool (the standard branch of <c>getToolNotFoundMessage</c>; the skill, MCP and opt-in
    /// tool branches are S-61/S-62).
    /// </summary>
    public static string GetToolNotFoundMessage(string unknownToolName, IEnumerable<string> registeredToolNames, int topN = DefaultTopN)
    {
        // TODO(port): S-62 skill-name branch ("is a skill name, not a tool name") of getToolNotFoundMessage — skipped because skills are Phase 3
        // TODO(port): S-61 MCP-server-unavailable branch of getToolNotFoundMessage — skipped because MCP tools are Phase 2
        return $"Tool \"{unknownToolName}\" not found in registry. Tools must use the exact names that are registered."
            + GetToolSuggestion(unknownToolName, registeredToolNames, topN);
    }
}
