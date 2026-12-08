using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Core.Tools;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>Everything a tool may need besides the current run.</summary>
internal sealed partial record ToolServices(
	ISearchProvider Search,
	Workspace Workspace,
	SkillLibrary Skills,
	MemoryHub Memory,
	IDeviceActions Device,
	Func<string, bool> IsEnabled,
	TaskBoard Tasks,
	CronStore Cron,
	BackgroundJobs Background,
	Func<PermissionMode> Mode,
	Action<PermissionMode> SetMode,
	Func<string, bool> AutoApproved,
	LoadedTools Loaded,
	Func<bool> LazyTools,
	IReadOnlyList<AIFunction>? CustomTools = null,
	IReadOnlyDictionary<string, AgentDefinition>? AgentDefinitions = null,
	Func<LoopRun?>? CurrentLoop = null,
	AgentLibrary? AgentFiles = null,
	Func<CancellationToken, Task>? MemoryReady = null,
	Func<int>? ResultChars = null,
	bool ShellCommands = false,
	IShellExecutor? ShellExecutor = null,
	bool ToolImages = true,
	int ToolImageTokenBudget = 6_000,
	HelperRegistry? Helpers = null,
	Func<string, IChatClient?>? ResolveModel = null,
	ISessionLinks? Sessions = null,
	Func<int>? ContextTokens = null,
	Func<string, bool?>? SkillRule = null,
	Action<string, string>? SkillInvoked = null)
{
	/// <summary>Waits (a few seconds at most, never throws) until the notes of an earlier version have been moved into the memory, so the first question after an upgrade does not see an empty memory.</summary>
	public Task WaitForMemoryAsync(CancellationToken ct) => MemoryReady?.Invoke(ct) ?? Task.CompletedTask;

	/// <summary>How many characters a tool result may have before it is cut; null when that is not known.</summary>
	public int? MaxResultChars => ResultChars?.Invoke();

	/// <summary>Tools of in-process MCP servers (<see cref="McpSdkServer"/>) and of MCP servers the agent connected to. They are always offered.</summary>
	public IReadOnlyList<AIFunction> Custom => CustomTools ?? [];

	/// <summary>Helper agents the host defined and the ones saved in the workspace's agents folder; Agent can start them by name. Read each time, so an agent saved in this conversation is there at once.</summary>
	public IReadOnlyDictionary<string, AgentDefinition> Agents
	{
		get
		{
			var all = new Dictionary<string, AgentDefinition>(StringComparer.OrdinalIgnoreCase);
			foreach (var (name, definition) in AgentFiles?.Load() ?? new Dictionary<string, AgentDefinition>())
				all[name] = definition;
			foreach (var (name, definition) in AgentDefinitions ?? new Dictionary<string, AgentDefinition>())
				all[name] = definition;
			return all;
		}
	}
}

