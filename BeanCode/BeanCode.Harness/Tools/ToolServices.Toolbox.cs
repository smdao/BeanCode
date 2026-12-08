using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>The tools as the agent loop sees them (<see cref="IAgentToolbox"/>).</summary>
internal sealed partial record ToolServices : IAgentToolbox
{
	bool IAgentToolbox.IsEnabled(string tool) => IsEnabled(tool);

	string IAgentToolbox.ToolTitle(string tool) => ToolTable.All.FirstOrDefault(d => d.Name == tool)?.Title ?? tool;

	PermissionMode IAgentToolbox.Mode => Mode();

	bool IAgentToolbox.LazyTools => LazyTools();

	IReadOnlyList<AIFunction> IAgentToolbox.CreateAll(AgentRun run) => ToolTable.Create(run, this);

	AIFunction? IAgentToolbox.CreateFindTools(AgentRun run) => ToolCatalog.CreateWrappedFindTools(run, this);

	string IAgentToolbox.DescribeCatalog() => ToolCatalog.Describe(this);

	// A model that runs its tools inside its own call (Apple Intelligence) keeps no tool results in the history, so the next message
	// would not know which id belongs to which task: the list is in the instructions of every message while it has tasks.
	string IAgentToolbox.DescribeTasks() => Tasks.Steps.Count == 0 ? "" : "\n\nThe current task list (use these ids with TaskUpdate):\n" + Tasks.Format();

	async Task<IReadOnlyList<string>> IAgentToolbox.RecentMemoriesAsync(int chars, CancellationToken ct)
	{
		await WaitForMemoryAsync(ct).ConfigureAwait(false);
		var recent = await Memory.SendAsync(new GetRecentMemories(chars), ct).ConfigureAwait(false);
		return recent.Problem is null ? recent.Texts : [];
	}
}
