using BeanCode.Sdk;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// What the agent loop needs from the tools (BeanCode.Harness.Tools implements it): which tools exist and are switched on,
/// the tools of a run, the lazy-loading catalog and the saved memory notes for the system prompt.
/// </summary>
internal interface IAgentToolbox
{
	/// <summary>False when the user switched the tool off.</summary>
	bool IsEnabled(string tool);

	/// <summary>The tool's title for messages ("Web search"), or its name.</summary>
	string ToolTitle(string tool);

	/// <summary>The permission mode right now.</summary>
	PermissionMode Mode { get; }

	/// <summary>True when the model starts with find_tools only.</summary>
	bool LazyTools { get; }

	/// <summary>True when the pictures a tool result carries go to the model (<c>AgentClientOptions.ToolImages</c>).</summary>
	bool ToolImages { get; }

	/// <summary>How many tokens of those pictures stay as pictures in a call (<c>AgentClientOptions.ToolImageTokenBudget</c>).</summary>
	int ToolImageTokenBudget { get; }

	/// <summary>The tools find_tools loaded in this conversation.</summary>
	LoadedTools Loaded { get; }

	/// <summary>Every enabled tool, wrapped for this run (permission checks, progress, results).</summary>
	IReadOnlyList<AIFunction> CreateAll(AgentRun run);

	/// <summary>find_tools for this run, or null when every tool is loaded.</summary>
	AIFunction? CreateFindTools(AgentRun run);

	/// <summary>The catalog of tools find_tools can still load, for the system prompt.</summary>
	string DescribeCatalog();

	/// <summary>The conversation's task list with its ids, for the system prompt; empty when there are no tasks.</summary>
	string DescribeTasks();

	/// <summary>The newest saved notes within <paramref name="chars"/> characters, oldest first; none when they cannot be read.</summary>
	Task<IReadOnlyList<string>> RecentMemoriesAsync(int chars, CancellationToken ct);
}

/// <summary>A skill the user started with /name (BeanCode.Harness.Skills implements it with SkillRun).</summary>
internal interface ISkillRun
{
	string Name { get; }

	string Instructions { get; }

	IReadOnlyList<string> Steps { get; }

	string? AdvanceOn { get; }

	IReadOnlyList<string>? Tools { get; }
}
