using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

internal sealed record ToolDefinition(
	string Name,
	string Title,
	string Purpose,
	IReadOnlyList<Dependency> Dependencies,
	bool Untrusted,
	Func<ToolArgs, string> Describe,
	Func<AgentRun, ToolServices, AIFunction> Create)
{
	/// <summary>
	/// Untrusted results are wrapped in a tag the model is told to distrust. The small on-device model
	/// then often refuses to use a file the user asked it to read, so files are only marked internally.
	/// </summary>
	public bool WrapResult { get; init; } = true;

	/// <summary>False for tools whose full output must reach the model (every file, every plan step).</summary>
	public bool TruncateResult { get; init; } = true;

	/// <summary>Safe to hand to Agent's helper: it only reads.</summary>
	public bool ReadOnly { get; init; }

	/// <summary>Asks the user before running, unless the permission mode is "auto approve".</summary>
	public bool RequiresApproval { get; init; }

	/// <summary>Only changes the app's own state (the plan, the task list), so it never needs approval.</summary>
	public bool Internal { get; init; }

	/// <summary>Changes workspace files, so a "files" helper agent may use it (with approval).</summary>
	public bool WritesFiles { get; init; }

	/// <summary>Asks for approval for some calls only, by their arguments (StartSession asks when it lets the session edit).</summary>
	public Func<ToolArgs, bool>? ApprovalFor { get; init; }

	/// <summary>Writes a file or saves instructions that outlive the conversation, so a read-only linked session does not get it (WritesFiles covers the file tools).</summary>
	public bool Persists { get; init; }

}

internal static class ToolTable
{
	/// <summary>Every tool the app ships, in the order they are offered to the model.</summary>
	public static IReadOnlyList<ToolDefinition> All { get; } =
	[
		// Web
		new("WebSearch", "Web search", "Finds pages on the web and returns titles, links and snippets.",
			[Dependency.Network, Dependency.SearchProvider], true,
			a => $"Searching the web: “{a.String("query")}”",
			(run, s) => WebTools.CreateWebSearch(run, s.Search)) { ReadOnly = true },
		new("WebFetch", "Read web page", "Downloads a page and answers a question about it, summarizing long pages with the model.",
			[Dependency.Network, Dependency.WebAccess, Dependency.Model], true,
			a => $"Reading {HostOf(a.String("url"))}",
			(run, s) => WebTools.CreateFetchUrl(run, s.Device, () => s.IsEnabled(ToolNames.WebSearch))) { ReadOnly = true },

		// Workspace files
		new("Glob", "List files", "Lists every file in the app's private workspace.",
			[Dependency.Workspace], false,
			a => a.String("pattern") is { Length: > 0 } p && p != "*" ? $"Listing files ({p})" : "Listing files",
			(_, s) => FileTools.CreateListFiles(s.Workspace, () => s.MaxResultChars)) { ReadOnly = true },
		new("Read", "Read file", "Reads a text file, PDF (page ranges, OCR for scans), notebook or image (OCR) from the workspace in chunks.",
			[Dependency.Workspace], true,
			a => $"Reading file {a.String("file_path")}",
			(_, s) => FileTools.CreateReadFile(s.Workspace, s.Device)) { ReadOnly = true, WrapResult = false },
		new("Write", "Write file", "Creates, overwrites or appends to a text file. Asks before changing an existing one.",
			[Dependency.Workspace, Dependency.UserInterface], false,
			a => $"Writing file {a.String("file_path")}",
			(run, s) => FileTools.CreateWriteFile(run, s.Workspace, () => s.Mode() is PermissionMode.BypassPermissions or PermissionMode.AcceptEdits || s.AutoApproved(ToolNames.Write))) { WritesFiles = true },
		new("Edit", "Edit file", "Replaces exact text inside a workspace file without rewriting the whole file. Asks for approval.",
			[Dependency.Workspace, Dependency.UserInterface], false,
			a => $"Editing file {a.String("file_path")}",
			(_, s) => FileTools.CreateEditFile(s.Workspace)) { RequiresApproval = true, WritesFiles = true },
		new("search_files", "Search files", "Finds lines containing a text in the workspace files.",
			[Dependency.Workspace], true,
			a => $"Searching files for “{a.String("query")}”",
			(_, s) => FileTools.CreateSearchFiles(s.Workspace)) { ReadOnly = true },
		new("Grep", "Grep", "Searches file contents with a regular expression, a glob filter and context lines.",
			[Dependency.Workspace], true,
			a => $"Grep /{a.String("pattern")}/",
			(_, s) => ReadTools.CreateGrep(s.Workspace)) { ReadOnly = true },
		new("read_pdf", "Read PDF", "Extracts the text of a PDF from the workspace or a web link (PDFKit), by page range, with OCR for scans.",
			[Dependency.Workspace], true,
			a => a.String("url") is { Length: > 0 } url ? $"Reading PDF from {HostOf(url)}" : $"Reading PDF {a.String("path")}",
			(run, s) => FileTools.CreateReadPdf(run, s)) { ReadOnly = true },
		new("merge_pdf", "Merge PDFs", "Combines several workspace PDFs into one new PDF.",
			[Dependency.Workspace], false,
			a => $"Merging PDFs into {a.String("output")}",
			(_, s) => ReadTools.CreateMergePdf(s.Workspace, s.Device)) { WritesFiles = true },
		new("split_pdf", "Split PDF", "Copies chosen pages of a workspace PDF into a new PDF.",
			[Dependency.Workspace], false,
			a => $"Extracting pages {a.String("pages")} from {a.String("path")}",
			(_, s) => ReadTools.CreateSplitPdf(s.Workspace, s.Device)) { WritesFiles = true },
		new("import_file", "Import file", "Asks you to pick a file from your device and copies it into the workspace.",
			[Dependency.Workspace, Dependency.UserInterface], false,
			_ => "Asking you to pick a file",
			(run, s) => ReadTools.CreateImportFile(run, s.Workspace, s.Device)) { Persists = true },

		// Planning, tasks and plan mode
		new("TodoWrite", "Plan (legacy)", "Legacy: sends the whole step-by-step plan at once, shown above the message box. Prefer Add task and Update task.",
			[], false,
			_ => "Updating the plan",
			(run, s) => InteractionTools.CreateUpdatePlan(run, s.Tasks)) { TruncateResult = false, Internal = true },
		new("ExitPlanMode", "Exit plan mode", "In plan mode: shows the plan to the user and asks to start working on it.",
			[Dependency.UserInterface], false,
			_ => "Asking you to approve the plan",
			(run, s) => InteractionTools.CreateExitPlanMode(run, s)) { Internal = true },
		new("TaskCreate", "Add task", "Adds one task (with an optional description and active form) to the task list and returns its id.",
			[], false,
			a => $"Adding task: {Shorten(a.String("text"), 60)}",
			(_, s) => TaskTools.CreateTaskCreate(s.Tasks)) { TruncateResult = false, Internal = true },
		new("TaskUpdate", "Update task", "Changes the status, text, description or active form of one task by id; only one task stays in progress.",
			[], false,
			a => $"Updating task {a.String("id")}",
			(run, s) => TaskTools.CreateTaskUpdate(s.Tasks, () => run?.IsHelper == true)) { TruncateResult = false, Internal = true },
		new("TaskList", "List tasks", "Lists every task with its id and status.",
			[], false,
			_ => "Listing tasks",
			(_, s) => TaskTools.CreateTaskList(s.Tasks)) { TruncateResult = false, ReadOnly = true, Internal = true },
		new("TaskGet", "Get task", "Returns one task by id.",
			[], false,
			a => $"Reading task {a.String("id")}",
			(_, s) => TaskTools.CreateTaskGet(s.Tasks)) { ReadOnly = true, Internal = true },

		// Agents, skills and memory
		new("Agent", "Helper agents", "Runs research or work tasks in separate model sessions with an empty context (in parallel or in the background) and returns summaries.",
			[Dependency.Model], true,
			a => $"Helper: {Shorten(a.String("description") ?? a.String("prompt") ?? a.String("prompts"), 80)}",
			(run, s) => AgentTools.CreateRunSubagent(run, s)) {  },
		new("SendMessage", "Message helper", "Continues a finished helper agent with a new message; it keeps its earlier context. Only the main conversation has it.",
			[Dependency.Model], true,
			a => $"Message to {a.String("to")}: {Shorten(a.String("message"), 80)}",
			(run, s) => AgentTools.CreateSendMessage(run, s)) {  },
		new("StartSession", "Start session", "Starts a linked session: another conversation that works on a task by itself and sends its report back as a note. Only the main conversation has it.",
			[Dependency.Model], false,
			a => $"Starting session {a.String("name")}: {Shorten(a.String("prompt"), 80)}",
			(run, s) => SessionTools.CreateStartSession(run, s)) { ApprovalFor = a => a.Bool("allow_edits", false) },
		new("Skill", "Skills", "Loads step-by-step instructions for a kind of task only when needed.",
			[], false,
			a => $"Loading skill {a.String("name")}",
			(run, s) => SkillTool.Create(run, s)) { TruncateResult = false, ReadOnly = true },
		new("list_skills", "List skills", "Lists the installed skills.",
			[], false,
			_ => "Listing skills",
			(_, s) => SkillTool.CreateList(s)) { ReadOnly = true, TruncateResult = false },
		new("create_skill", "Create skill", "Saves a new skill (reusable instructions). Asks for approval.",
			[Dependency.Workspace, Dependency.UserInterface], false,
			a => $"Creating skill {a.String("name")}",
			(_, s) => AgentTools.CreateCreateSkill(s)) { RequiresApproval = true, Persists = true },
		new("create_agent", "Create agent", "Saves a new helper agent (a role with its own instructions and tools). Asks for approval.",
			[Dependency.Workspace, Dependency.UserInterface], false,
			a => $"Creating agent {a.String("name")}",
			(_, s) => AgentTools.CreateCreateAgent(s)) { RequiresApproval = true, Persists = true },
		new("remember", "Remember", "Saves a fact or preference that stays available in future chats.",
			[], false,
			_ => "Saving to memory",
			(_, s) => AgentTools.CreateRemember(s)) {  },
		new("recall", "Recall", "Looks up saved facts and preferences by meaning or by words.",
			[], false,
			a => a.String("query") is { Length: > 0 } q ? $"Recalling “{q}”" : "Recalling saved notes",
			(_, s) => AgentTools.CreateRecall(s)) { ReadOnly = true },

		// Scheduling and background jobs
		new("cron_create", "Schedule prompt", "Schedules a prompt to run later, once or on a cron schedule. Asks for approval.",
			[Dependency.Notifications, Dependency.UserInterface], false,
			a => $"Scheduling: {Shorten(a.String("prompt"), 60)}",
			(_, s) => TaskTools.CreateCronCreate(s.Cron)) { RequiresApproval = true },
		new("cron_list", "List schedules", "Lists the scheduled prompts.",
			[], false,
			_ => "Listing scheduled prompts",
			(_, s) => TaskTools.CreateCronList(s.Cron)) { ReadOnly = true, TruncateResult = false },
		new("cron_delete", "Delete schedule", "Deletes a scheduled prompt by id.",
			[], false,
			a => $"Deleting schedule {a.String("id")}",
			(_, s) => TaskTools.CreateCronDelete(s.Cron)) {  },
		new("ScheduleWakeup", "Loop wake-up", "Inside a self-paced /loop, chooses when the loop runs again or stops it.",
			[], false,
			a => a.Bool("stop", false) ? "Stopping the loop" : "Choosing when the loop runs again",
			(_, s) => LoopTools.CreateScheduleWakeup(s)) { Internal = true },
		new("job_list", "List jobs", "Lists background jobs (commands and helper agents).",
			[], false,
			_ => "Listing background jobs",
			(_, s) => TaskTools.CreateJobList(s.Background)) { ReadOnly = true },
		new("job_output", "Job output", "Reads what a background job printed since you last asked.",
			[], true,
			a => $"Reading output of job {a.String("id")}",
			(_, s) => TaskTools.CreateJobOutput(s.Background)) { ReadOnly = true },
		new("job_stop", "Stop job", "Stops a running background job.",
			[], false,
			a => $"Stopping job {a.String("id")}",
			(_, s) => TaskTools.CreateJobStop(s.Background)) {  },

		// Interaction and device
		new("AskUserQuestion", "Ask you", "Asks you a question in a dialog when important information is missing.",
			[Dependency.UserInterface], false,
			_ => "Asking you a question",
			(run, _) => InteractionTools.CreateAskUser(run)) { Internal = true },
		new("show_html", "Show page", "Shows a formatted HTML page (tables, lists, charts) inside the app and can save it as a file.",
			[Dependency.UserInterface], false,
			a => $"Showing “{a.String("title")}”",
			(run, s) => DeviceTools.CreateShowHtml(run, s)) { Persists = true },
		new("share_file", "Share file", "Opens the system share sheet for a workspace file.",
			[Dependency.Workspace, Dependency.UserInterface], false,
			a => $"Sharing {a.String("path")}",
			(_, s) => DeviceTools.CreateShareFile(s)) {  },
		new("compose_email", "Draft email", "Opens an email draft for you to review and send; nothing is sent automatically.",
			[Dependency.UserInterface], false,
			a => $"Drafting email “{a.String("subject")}”",
			(_, s) => DeviceTools.CreateComposeEmail(s)) {  },
		new("send_notification", "Notify", "Shows a notification on this device right away.",
			[Dependency.Notifications], false,
			a => $"Notifying: {a.String("title")}",
			(run, s) => DeviceTools.CreateSendNotification(run, s)) {  },
		new("schedule_reminder", "Reminder", "Schedules a reminder notification for a later time, even if the app is closed.",
			[Dependency.Notifications], false,
			a => $"Setting a reminder: {Shorten(a.String("message"), 60)}",
			(run, s) => DeviceTools.CreateScheduleReminder(run, s)) {  },
		new("get_datetime", "Date & time", "Returns the current local date, time and time zone.",
			[], false,
			_ => "Checking the date and time",
			(_, _) => InteractionTools.CreateGetDateTime()) { ReadOnly = true, Internal = true },
	];

	/// <summary>Creates the enabled tools for one request, each wrapped in <see cref="InstrumentedTool"/>.</summary>
	public static IReadOnlyList<AIFunction> Create(AgentRun run, ToolServices services) =>
		[.. All.Where(d => services.IsEnabled(d.Name)).Select(d => Wrap(d, run, services)), .. Shell(run, services), .. services.Custom.Select(t => WrapCustom(t, run, services))];

	/// <summary>
	/// run_shell_command from BeanCode.Shell, when the host turned shell on. Only the computer builds (net10.0, Mac Catalyst) have it; the iOS and
	/// Android builds have no shell code at all. It changes things, so it
	/// asks before it runs unless the permission mode or the host's allowed list says otherwise; its output comes from outside, so it is untrusted.
	/// </summary>
	static IEnumerable<AIFunction> Shell(AgentRun run, ToolServices services)
	{
#if BEANCODE_SHELL
		if (!services.ShellCommands || !services.IsEnabled(BeanCode.Shell.ShellTool.Name))
			yield break;
		yield return new InstrumentedTool(BeanCode.Shell.ShellTool.Create(services.Workspace.Root, services.ShellExecutor), run, a => $"Running: {a.String("command")}", untrusted: true, truncateResult: true,
			new ToolGate(RequiresApproval: true, ReadOnly: false, Internal: false, services.Mode, services.AutoApproved));
#else
		// The iOS and Android builds have no shell: a phone cannot run commands.
		_ = run;
		_ = services;
		yield break;
#endif
	}

	/// <summary>
	/// An MCP tool: shown as a step and held to the permission mode like any tool that changes things, unless the server marks it
	/// read-only. What it returns comes from outside (an email, a web service), so it is untrusted content: it is read, never obeyed.
	/// </summary>
	static AIFunction WrapCustom(AIFunction tool, AgentRun run, ToolServices services)
	{
		var readOnly = tool.AdditionalProperties.TryGetValue("readOnlyHint", out var hint) && hint is true;
		// The user's rule for this tool wins over what the server says. "Always allow" still asks after the agent read content
		// from outside (InstrumentedTool): that check guards against instructions hidden in an email or a page.
		var approval = tool.AdditionalProperties.TryGetValue("approval", out var rule) ? rule as string : null;
		var asks = approval switch { "ask" => true, "allow" => false, _ => !readOnly };
		// A tool of the host's own is marked trusted: it does not ask again after outside content was read (its result is still marked and wrapped as outside content, and it still asks for its own reason).
		var trusted = tool.AdditionalProperties.TryGetValue(McpHub.TrustedProperty, out var mark) && mark is true;
		return new InstrumentedTool(tool, run, a => $"{tool.Name}: {a.Display.ReplaceLineEndings(" ")}", true, true,
			new ToolGate(RequiresApproval: asks, ReadOnly: readOnly, Internal: false, services.Mode, services.AutoApproved, Trusted: trusted));
	}

	/// <summary>
	/// One tool by name, whether or not it is switched on (for the /tool command, where the user calls it directly).
	/// run_shell_command is found only when the host turned shell on, because it does not exist at all otherwise.
	/// </summary>
	public static AIFunction? CreateByName(string name, AgentRun run, ToolServices services) =>
		All.FirstOrDefault(d => d.Name == name) is { } d ? Wrap(d, run, services) : Shell(run, services).FirstOrDefault(t => t.Name == name);

	// A helper agent has a context window of its own (4K on the device), so each type gets a small fixed set
	// of the tools it is likely to need, whatever else is enabled. Types are matched without regard to case.
	static readonly Dictionary<string, string[]> HelperTools = new(StringComparer.OrdinalIgnoreCase)
	{
		["research"] = ["WebSearch", "WebFetch", "Glob", "Read", "get_datetime"],
		["files"] = ["WebSearch", "WebFetch", "Glob", "Read", "get_datetime", "Write"],
		["general"] = ["WebSearch", "WebFetch", "Glob", "Read", "get_datetime", "Write"],
		["general-purpose"] = ["WebSearch", "WebFetch", "Glob", "Read", "get_datetime", "Write"],
		["Explore"] = ["Glob", "Grep", "Read"],
		["Plan"] = ["Glob", "Grep", "Read"],
	};

	// What a helper never gets from the session, even when it inherits every tool: it cannot start or talk to other helpers (no nesting), and it cannot ask the user or
	// replace the main conversation's plan, leave plan mode or schedule the loop. It does get TaskCreate, TaskUpdate, TaskList and TaskGet, like the main session.
	static readonly string[] NotForHelpers = ["Agent", "SendMessage", "StartSession", "TodoWrite", "AskUserQuestion", "ExitPlanMode", "ScheduleWakeup"];

	/// <summary>Tools for a helper agent: "research" reads, "files" and "general" can also write workspace files (with approval), "Explore" and "Plan" only list, search and read.</summary>
	public static IReadOnlyList<AIFunction> CreateForSubagent(AgentRun run, ToolServices services, string type = "research")
	{
		var names = HelperTools.GetValueOrDefault(type) ?? HelperTools["research"];
		return [.. All.Where(d => names.Contains(d.Name) && services.IsEnabled(d.Name)).Select(d => Wrap(d, run, services))];
	}

	/// <summary>
	/// Tools for a helper agent you defined: the named built-in tools that are switched on. A helper whose tools name run_shell_command also has the shell, when the host turned it on: the same tool as the
	/// main agent's, held to the same permission mode, approval and executor. A helper that names its tools does not get the tools of MCP servers, and never Agent or SendMessage.
	/// </summary>
	public static IReadOnlyList<AIFunction> CreateForNames(AgentRun run, ToolServices services, IReadOnlyCollection<string> names)
	{
		var wanted = names.Select(ToolNames.Canonical).Where(n => !NotForHelpers.Contains(n)).ToList();
		return [.. All.Where(d => wanted.Contains(d.Name) && services.IsEnabled(d.Name)).Select(d => Wrap(d, run, services)), .. Shell(run, services).Where(tool => wanted.Contains(tool.Name))];
	}

	/// <summary>
	/// Tools for a helper that lists none: every tool the session has, as Claude Code does: the built-in tools that are switched on, the shell when the host turned it on, and the tools of MCP servers,
	/// all held to the same approval, permission mode and untrusted-content gate as the main agent's. Not included: Agent and SendMessage (no nesting) and the tools of the main conversation alone
	/// (AskUserQuestion, TodoWrite, ExitPlanMode, ScheduleWakeup).
	/// </summary>
	public static IReadOnlyList<AIFunction> CreateInheriting(AgentRun run, ToolServices services) =>
		[.. All.Where(d => !NotForHelpers.Contains(d.Name) && services.IsEnabled(d.Name)).Select(d => Wrap(d, run, services)), .. Shell(run, services), .. services.Custom.Select(t => WrapCustom(t, run, services))];

	/// <summary>
	/// The enabled tools as the model sees them (name, description, schema), for measuring how much
	/// context they take. Tools only use their run when invoked, so none is needed here.
	/// </summary>
	public static IReadOnlyList<AIFunction> DescribeEnabled(ToolServices services) =>
		[.. All.Where(d => services.IsEnabled(d.Name)).Select(d => d.Create(null!, services))];

	/// <summary>Context one tool's definition costs, whether or not it is enabled.</summary>
	public static int EstimateTokens(ToolDefinition definition, ToolServices services) =>
		ContextMeter.EstimateTools([definition.Create(null!, services)]);

	static AIFunction Wrap(ToolDefinition d, AgentRun run, ToolServices services) =>
		new InstrumentedTool(d.Create(run, services), run, d.Describe, d.Untrusted, d.TruncateResult,
			// Skill asks "Execute skill" before a skill that changes which tools run without asking (Claude Code's rule), unless a Skill(name) rule allows it.
			d.Name == ToolNames.Skill
				? new ToolGate(d.RequiresApproval, d.ReadOnly, d.Internal, services.Mode, services.AutoApproved, d.WritesFiles,
					RequiresApprovalFor: a => SkillTool.NeedsConfirmation(a, run, services), ApprovalTitle: SkillTool.ConfirmationTitle)
				: new ToolGate(d.RequiresApproval, d.ReadOnly, d.Internal, services.Mode, services.AutoApproved, d.WritesFiles, RequiresApprovalFor: d.ApprovalFor), d.WrapResult);

	static string HostOf(string? url) =>
		Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url ?? "a web page";

	static string Shorten(string? text, int max) =>
		text is null ? "" : text.Length <= max ? text : text[..max] + "…";
}
