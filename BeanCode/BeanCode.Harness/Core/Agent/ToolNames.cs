using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Text.RegularExpressions;

namespace BeanCode.Sdk;

/// <summary>
/// Names of the built-in tools. They follow Claude Code (<c>Read</c>, <c>Write</c>, <c>Edit</c>, <c>Glob</c>, <c>Grep</c>,
/// <c>WebSearch</c>, <c>WebFetch</c>, <c>Agent</c>, <c>Skill</c>, <c>AskUserQuestion</c>, <c>TodoWrite</c>...), so the
/// lists in <see cref="AgentClientOptions"/> and the hook matchers written for the Claude Agent SDK work unchanged.
/// The older snake_case names (<c>read_file</c>, <c>run_subagent</c>...) and <c>Task</c> are still understood.
/// </summary>
public static class ToolNames
{
	public const string Read = "Read";
	public const string Write = "Write";
	public const string Edit = "Edit";
	public const string Glob = "Glob";
	public const string Grep = "Grep";
	public const string WebSearch = "WebSearch";
	public const string WebFetch = "WebFetch";
	public const string Agent = "Agent";
	public const string Skill = "Skill";
	public const string AskUserQuestion = "AskUserQuestion";
	public const string TodoWrite = "TodoWrite";
	public const string TaskCreate = "TaskCreate";
	public const string TaskUpdate = "TaskUpdate";
	public const string TaskList = "TaskList";
	public const string TaskGet = "TaskGet";
	public const string SendMessage = "SendMessage";
	public const string ExitPlanMode = "ExitPlanMode";
	public const string ScheduleWakeup = "ScheduleWakeup";
	public const string StartSession = "StartSession";

	// Old name or other spelling -> current name.
	static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
	{
		["read_file"] = Read,
		["write_file"] = Write,
		["edit_file"] = Edit,
		["list_files"] = Glob,
		["web_search"] = WebSearch,
		["fetch_url"] = WebFetch,
		["run_subagent"] = Agent,
		["Task"] = Agent,
		["load_skill"] = Skill,
		["ask_user"] = AskUserQuestion,
		["update_plan"] = TodoWrite,
		["task_create"] = TaskCreate,
		["task_update"] = TaskUpdate,
		["task_list"] = TaskList,
		["task_get"] = TaskGet,
		["exit_plan_mode"] = ExitPlanMode,
		[Read] = Read, [Write] = Write, [Edit] = Edit, [Glob] = Glob, [Grep] = Grep, [WebSearch] = WebSearch, [WebFetch] = WebFetch,
		[Agent] = Agent, [Skill] = Skill, [AskUserQuestion] = AskUserQuestion, [TodoWrite] = TodoWrite,
		[TaskCreate] = TaskCreate, [TaskUpdate] = TaskUpdate, [TaskList] = TaskList, [TaskGet] = TaskGet, [ExitPlanMode] = ExitPlanMode,
	};

	// Current name -> the name an earlier version used (settings saved by the app are keyed by it).
	static readonly Dictionary<string, string> Legacy = new()
	{
		[Read] = "read_file", [Write] = "write_file", [Edit] = "edit_file", [Glob] = "list_files", [WebSearch] = "web_search",
		[WebFetch] = "fetch_url", [Agent] = "run_subagent", [Skill] = "load_skill", [AskUserQuestion] = "ask_user",
		[TodoWrite] = "update_plan", [TaskCreate] = "task_create", [TaskUpdate] = "task_update", [TaskList] = "task_list", [TaskGet] = "task_get",
		[ExitPlanMode] = "exit_plan_mode",
	};

	/// <summary>The current name of a tool given by any spelling: <c>read_file</c> and <c>read</c> both give <c>Read</c>. Other names are returned as they are.</summary>
	public static string Canonical(string name) =>
		Aliases.TryGetValue(name.Trim(), out var current) ? current : name.Trim();

	/// <summary>The shell tool (BeanCode.Shell). Claude Code calls it <c>Bash</c>.</summary>
	public const string Shell = "run_shell_command";

	/// <summary>The name Claude Code gives a BeanCode tool, as hooks written for Claude Code expect it: the shell is <c>Bash</c>; the others have the same name.</summary>
	public static string ClaudeName(string toolName) => Canonical(toolName) == Shell ? "Bash" : Canonical(toolName);

	/// <summary>BeanCode's name of a tool named the way Claude Code names it: <c>Bash</c> is the shell; other names as <see cref="Canonical"/> gives them.</summary>
	public static string FromClaude(string name) => name.Trim().Equals("Bash", StringComparison.OrdinalIgnoreCase) ? Shell : Canonical(name);

	/// <summary>The name an earlier version used for the tool, or null when it never had another.</summary>
	public static string? LegacyName(string name) => Legacy.GetValueOrDefault(Canonical(name));

	/// <summary>
	/// True when <paramref name="entry"/> from an options list names the tool. An entry is a tool name in any spelling,
	/// a name ending in <c>*</c> (<c>mcp__files__*</c>), or an MCP server (<c>mcp__files</c>) for all of its tools.
	/// </summary>
	public static bool Matches(string entry, string toolName)
	{
		entry = entry.Trim();
		if (entry.EndsWith('*'))
			return toolName.StartsWith(entry[..^1], StringComparison.OrdinalIgnoreCase);
		var wanted = Canonical(entry);
		if (string.Equals(wanted, toolName, StringComparison.OrdinalIgnoreCase))
			return true;
		return wanted.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase) && !wanted[5..].Contains("__", StringComparison.Ordinal)
			&& toolName.StartsWith(wanted + "__", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>True when any entry of the list names the tool.</summary>
	public static bool MatchesAny(IEnumerable<string>? entries, string toolName) =>
		entries is not null && entries.Any(e => Matches(e, toolName));

	/// <summary>
	/// True when a hook <paramref name="matcher"/> (a regular expression over the whole tool name, like <c>Write|Edit</c> or
	/// <c>mcp__files__.*</c>) selects the tool. Null, empty and <c>*</c> select every tool. The tool's other names are tried too.
	/// </summary>
	public static bool MatcherSelects(string? matcher, string toolName)
	{
		if (string.IsNullOrWhiteSpace(matcher) || matcher == "*")
			return true;
		var names = new List<string> { toolName };
		if (LegacyName(toolName) is { } old)
			names.Add(old);
		if (toolName == Agent)
			names.Add("Task");
		// A hook written for Claude Code names the shell Bash.
		if (toolName == Shell)
			names.Add("Bash");
		try
		{
			var regex = new Regex("^(?:" + matcher + ")$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
			return names.Any(regex.IsMatch);
		}
		catch (ArgumentException)
		{
			return names.Contains(matcher);
		}
	}
}
