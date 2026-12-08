using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>
/// Lazy tool loading. The model starts with one tool, find_tools, and a one-line-per-group list of the others.
/// find_tools takes exact tool names, nothing else: its schema lists the names that can still be loaded as an
/// enum, so the model can only answer with a registered name and the app does no matching of its own. Every
/// tool it names is loaded and stays loaded for the conversation. Sending all tool definitions with every
/// request costs more of the on-device model's 4,096 tokens than there is room for.
/// </summary>
internal static class ToolCatalog
{
	public const string FindToolsName = "find_tools";

	/// <summary>A window this size or smaller is a small one (the 4,096 tokens of the on-device model): find_tools is careful with it.</summary>
	public const int SmallContextTokens = 8_192;

	/// <summary>The most tools one find_tools call loads in a small window. A model that answers with every name at once (31 schemas are about 4,100 tokens) would fill the whole window.</summary>
	public const int MaxToolsPerCallSmall = 3;

	/// <summary>The share of a small window the loaded tools' definitions may take, so the instructions, the conversation and the answer still fit.</summary>
	public const double ToolShareSmall = 0.45;

	static readonly string[] GroupOrder = ["web", "files", "pdf", "plan", "agents", "memory", "schedule", "device", "time", "ask"];

	static readonly Dictionary<string, string> GroupLabels = new()
	{
		["web"] = "search the web, read web pages",
		["files"] = "read, search and write workspace files",
		["pdf"] = "read, merge and split PDFs, import a file",
		["plan"] = "step-by-step plan and task list",
		["agents"] = "helper agents, linked sessions and skills",
		["memory"] = "remember and recall notes",
		["schedule"] = "scheduled prompts, loops and background jobs",
		["device"] = "show a page, share, email, notify, remind",
		["time"] = "current date and time",
		["ask"] = "ask the user a question",
	};

	static readonly Dictionary<string, string> GroupOf = new()
	{
		["WebSearch"] = "web", ["WebFetch"] = "web",
		["Glob"] = "files", ["Read"] = "files", ["Write"] = "files", ["Edit"] = "files", ["search_files"] = "files", ["Grep"] = "files",
		["read_pdf"] = "pdf", ["merge_pdf"] = "pdf", ["split_pdf"] = "pdf", ["import_file"] = "pdf",
		["TodoWrite"] = "plan", ["TaskCreate"] = "plan", ["TaskUpdate"] = "plan", ["TaskList"] = "plan", ["TaskGet"] = "plan", ["ExitPlanMode"] = "plan",
		["Agent"] = "agents", ["SendMessage"] = "agents", ["StartSession"] = "agents", ["Skill"] = "agents", ["list_skills"] = "agents", ["create_skill"] = "agents", ["create_agent"] = "agents",
		["remember"] = "memory", ["recall"] = "memory",
		["cron_create"] = "schedule", ["cron_list"] = "schedule", ["cron_delete"] = "schedule", ["ScheduleWakeup"] = "schedule", ["job_list"] = "schedule", ["job_output"] = "schedule", ["job_stop"] = "schedule",
		["show_html"] = "device", ["share_file"] = "device", ["compose_email"] = "device", ["send_notification"] = "device", ["schedule_reminder"] = "device",
		["get_datetime"] = "time", ["AskUserQuestion"] = "ask",
	};

	/// <summary>Tools loaded with another one: a task list the model cannot update is no use, and the next message cannot load what it lacks without find_tools.</summary>
	static readonly Dictionary<string, string[]> Companions = new()
	{
		["TaskCreate"] = ["TaskUpdate"],
	};

	/// <summary>The tools the model may still ask for: switched on and not loaded yet.</summary>
	public static IReadOnlyList<string> NotLoaded(ToolServices services) =>
		[.. ToolTable.All.Where(d => d.Name != ToolNames.ExitPlanMode && services.IsEnabled(d.Name) && !services.Loaded.Contains(d.Name)).Select(d => d.Name),
		 // MCP and host tools often carry long schemas: offered up front they would fill the small model's window.
		 .. services.Custom.Where(c => !services.Loaded.Contains(c.Name)).Select(c => c.Name)];

	/// <summary>The part of the system prompt that lists the tools not loaded yet.</summary>
	public static string Describe(ToolServices services)
	{
		var notLoaded = NotLoaded(services);
		if (notLoaded.Count == 0)
			return "";
		var text = new StringBuilder("\n\nYou only have the tools listed as available. When a request needs one of the tools below (current information from the web, workspace files, a plan, a reminder...), call find_tools first with the exact names of the tools you need, then use them. Never invent data that needs a tool.\nTools you can load:\n");
		foreach (var group in GroupOrder)
		{
			var names = notLoaded.Where(n => GroupOf.GetValueOrDefault(n) == group).ToList();
			if (names.Count > 0)
				text.Append($"- {group} ({GroupLabels[group]}): {string.Join(", ", names)}\n");
		}
		var other = notLoaded.Where(n => !GroupOf.ContainsKey(n)).ToList();
		if (other.Count > 0)
			text.Append($"- other: {string.Join(", ", other)}\n");
		return text.ToString().TrimEnd();
	}

	/// <summary>
	/// find_tools, not wrapped (for measuring how much context it takes). Null when every enabled tool is already
	/// loaded: an enum with no values is not a valid schema, and there is nothing left to ask for.
	/// </summary>
	public static AIFunction? CreateFindTools(AgentRun run, ToolServices services)
	{
		var names = NotLoaded(services);
		if (names.Count == 0)
			return null;
		var schema = "{\"type\":\"object\",\"properties\":{\"tools\":{\"type\":\"array\",\"description\":\"Exact names of the tools to load\",\"items\":{\"type\":\"string\",\"enum\":" + JsonSerializer.Serialize(names) + "}}},\"required\":[\"tools\"]}";
		return new ToolFunction(
			FindToolsName,
			"Load the tools you need by their exact names, for example [\"WebSearch\", \"WebFetch\"].",
			schema,
			(args, _) =>
			{
				var asked = args.StringList("tools").Select(n => ToolNames.Canonical(n)).Where(n => n.Length > 0).Distinct().ToList();
				if (asked.Count == 0)
					return Task.FromResult($"No tool names given. Tools you can load: {string.Join(", ", NotLoaded(services))}.");
				var available = NotLoaded(services);
				var fresh = asked.Where(n => available.Contains(n, StringComparer.Ordinal)).ToList();
				var already = asked.Where(n => services.IsEnabled(n) && services.Loaded.Contains(n)).ToList();
				var unknown = asked.Except(fresh).Except(already).ToList();
				// A small window takes a few tools at a time, and only while their definitions fit its share.
				// A small window loads only a few per call: the tools the user named come first ("Use StartSession to...").
				fresh = [.. fresh.OrderBy(n => NamedIn(run.UserRequest, n) ? 0 : 1)];
				// Companions come after every tool the model asked for, so they never push one of those out.
				var companions = fresh.SelectMany(n => Companions.GetValueOrDefault(n) ?? []).Where(c => available.Contains(c, StringComparer.Ordinal) && !fresh.Contains(c, StringComparer.Ordinal)).Distinct().ToList();
				var (load, skippedForCount, skippedForRoom) = LimitForSmallContext(services, [.. fresh, .. companions], ContextMeter.Estimate(schema) + ContextMeter.Estimate("Load the tools you need by their exact names."));
				// A companion that did not fit was not asked for: the answer does not mention it.
				skippedForCount.RemoveAll(companions.Contains);
				skippedForRoom.RemoveAll(companions.Contains);
				if (services.Loaded.Add(load) > 0)
					run.OnToolsLoaded?.Invoke();
				var text = new StringBuilder();
				text.Append(load.Count > 0 ? $"Loaded: {string.Join(", ", load)}. You can call them now." : "Nothing new was loaded.");
				if (skippedForCount.Count > 0)
					text.Append($" Not loaded: {string.Join(", ", skippedForCount)}. At most {MaxToolsPerCallSmall} tools are loaded at a time here: use the ones you have, and ask for these later if you still need them.");
				if (skippedForRoom.Count > 0)
					text.Append($" Not loaded: {string.Join(", ", skippedForRoom)}. The tools already loaded fill the room this model has for tools; work with them.");
				if (already.Count > 0)
					text.Append($" Already loaded: {string.Join(", ", already)}.");
				if (unknown.Count > 0)
					text.Append($" Not a tool you can load: {string.Join(", ", unknown)}. Use these names: {string.Join(", ", NotLoaded(services))}.");
				return Task.FromResult(text.ToString());
			});
	}

	/// <summary>True when <paramref name="text"/> names the tool as a whole word.</summary>
	internal static bool NamedIn(string? text, string tool) =>
		!string.IsNullOrEmpty(text) && System.Text.RegularExpressions.Regex.IsMatch(text, $@"(?<![A-Za-z0-9_]){System.Text.RegularExpressions.Regex.Escape(tool)}(?![A-Za-z0-9_])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

	/// <summary>
	/// Which of the asked tools a call may load. A large window loads them all. A small one (<see cref="SmallContextTokens"/> or less) loads at most <see cref="MaxToolsPerCallSmall"/>, in the
	/// order they were asked, and none that would take the definitions of the loaded tools (and find_tools itself) over <see cref="ToolShareSmall"/> of the window.
	/// </summary>
	static (List<string> Load, List<string> SkippedForCount, List<string> SkippedForRoom) LimitForSmallContext(ToolServices services, List<string> fresh, int findToolsTokens)
	{
		var window = services.ContextTokens?.Invoke() ?? 0;
		if (window <= 0 || window > SmallContextTokens)
			return (fresh, [], []);
		var budget = (int)(window * ToolShareSmall);
		var used = findToolsTokens + services.Loaded.Names.Sum(n => DefinitionTokens(services, n));
		var load = new List<string>();
		var tooMany = new List<string>();
		var noRoom = new List<string>();
		foreach (var name in fresh)
		{
			var cost = DefinitionTokens(services, name);
			if (load.Count >= MaxToolsPerCallSmall)
				tooMany.Add(name);
			else if (used + cost > budget)
				noRoom.Add(name);
			else
			{
				load.Add(name);
				used += cost;
			}
		}
		return (load, tooMany, noRoom);
	}

	/// <summary>What one tool's definition costs when it is sent to the model; 0 for a name that is not a tool of this client.</summary>
	static int DefinitionTokens(ToolServices services, string name)
	{
		if (ToolTable.All.FirstOrDefault(d => d.Name == name) is { } definition)
			return ToolTable.EstimateTokens(definition, services);
		return services.Custom.FirstOrDefault(c => c.Name == name) is { } custom ? ContextMeter.EstimateTools([custom]) : 0;
	}

	/// <summary>find_tools wrapped like every other tool, so it shows up as a step and never asks for approval.</summary>
	public static AIFunction? CreateWrappedFindTools(AgentRun run, ToolServices services) =>
		CreateFindTools(run, services) is { } find
			? new InstrumentedTool(find, run, a => $"Loading tools: {string.Join(", ", a.StringList("tools").Distinct())}", false, true,
				new ToolGate(RequiresApproval: false, ReadOnly: true, Internal: true, services.Mode))
			: null;

	/// <summary>Everything the model has at the start of a request in lazy mode, for measuring context.</summary>
	public static IReadOnlyList<AIFunction> DescribeLazy(ToolServices services) =>
		[.. (CreateFindTools(null!, services) is { } find ? [find] : Array.Empty<AIFunction>()),
		 .. ToolTable.DescribeEnabled(services).Where(t => services.Loaded.Contains(t.Name) || t.Name == ToolNames.ExitPlanMode)];
}
