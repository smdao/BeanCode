using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Microsoft.Extensions.AI;
using System.Globalization;
using System.Text;

namespace BeanCode.Sdk;

/// <summary>The commands the SDK itself provides.</summary>
internal static class BuiltInCommands
{
	public static IReadOnlyList<SlashCommand> Create(AgentClient c) =>
	[
		SlashCommand.Text("help", "List the commands", ctx => Help(ctx.Client)),
		SlashCommand.Text("clear", "Start a new conversation; the old one stays in /sessions", _ =>
		{
			c.Reset();
			return "Started a new conversation. The previous one is kept: see /sessions and /resume.";
		}, aliases: ["new"]),
		SlashCommand.Text("rewind", "Take back your last message and the answer to it", _ =>
			c.Rewind() is { } taken
				? $"Took back: «{SessionStore.Shorten(taken, 120)}». Send it again or write something else."
				: "There is no message to take back."),
		SlashCommand.TextAsync("compact","Summarize the conversation to free context", async ctx => (await c.CompactCoreAsync(ctx.Cancellation).ConfigureAwait(false)).Message),
		InitCommand.Create(c),
		InitCompactCommand.Create(c),
		SlashCommand.Text("skills", "List skills; show, add or delete one", ctx => Skills(c, ctx.Args), "/skills [show NAME | add NAME | DESCRIPTION | INSTRUCTIONS | delete NAME]"),
		new("agents", "List helper agents; create, edit, show or delete one", ctx => Agents(c, ctx), "/agents [create | edit NAME | show NAME | delete NAME]"),
		SlashCommand.Text("mcp", "MCP servers and connectors: which connected and what tools they give", _ => Mcp(c)),
		PluginCommands.Create(c),
		SlashCommand.TextAsync("reload-plugins", "Activate pending plugin changes in the current session", ctx => c.ReloadPluginsCoreAsync(ctx.Cancellation)),
		SlashCommand.TextAsync("memory", "List or add notes that are kept for later chats", ctx => Memory(c, ctx), "/memory [add TEXT | forget N]"),
		SlashCommand.Text("tasks", "Show or clear the task list", ctx => Tasks(c, ctx.Args), "/tasks [clear]"),
		SlashCommand.Text("permissions", "Show or set the permission mode", ctx => Permissions(c, ctx.Args), "/permissions [default | edits | plan | bypass]"),
		SlashCommand.TextAsync("sessions", "List the saved conversations and the linked sessions; show, stop or resume a linked session", ctx => SessionsAsync(c, ctx), "/sessions [list | show NAME | stop [NAME] | resume NAME]"),
		SlashCommand.Text("save", "Give this conversation a name (it is saved as you go)", ctx => Save(c, ctx.Args), "/save NAME", ["rename"]),
		SlashCommand.Text("resume", "Open a saved conversation", ctx => Resume(c, ctx.Args), "/resume ID or part of its name"),
		SlashCommand.Text("export", "Save this conversation as a markdown file in the workspace", _ => Export(c)),
		SlashCommand.Text("cron", "Scheduled prompts: list, add, at, delete", ctx => Cron(c, ctx.Args), "/cron [add MIN HOUR DAY MONTH WEEKDAY | PROMPT | at YYYY-MM-DD HH:MM | PROMPT | delete ID]"),
		new("loop", "Repeat a prompt: every N minutes, or when the agent decides", ctx => Loop(c, ctx), "/loop 5m PROMPT · /loop PROMPT · /loop list · /loop stop ID|all"),
		SlashCommand.Text("jobs", "Background jobs: list or stop one", ctx => Jobs(c, ctx.Args), "/jobs [stop ID]"),
		SlashCommand.TextAsync("tool", "Call one tool directly, without the model", ctx => Tool(c, ctx), "/tool NAME {JSON}"),
	];

	static string Help(AgentClient c)
	{
		var text = new StringBuilder("Commands\n");
		foreach (var command in c.Commands)
			text.Append($"/{command.Name} — {command.Description}{(command.Usage.Length > 0 ? $"  ({command.Usage})" : "")}\n");
		text.Append("/NAME TASK — run an installed skill (see /skills)");
		return text.ToString();
	}

	static string Mcp(AgentClient c)
	{
		var names = c.McpServerNames;
		if (names.Count == 0)
			return "No MCP servers or connectors. Add one on the Connect page.";
		var status = c.McpStatus;
		var origins = c.McpPluginOrigins;
		var text = new StringBuilder($"{names.Count} MCP server(s):\n");
		foreach (var name in names)
		{
			var s = status.FirstOrDefault(x => x.Name == name);
			var from = origins.TryGetValue(name, out var plugin) ? $" (plugin {plugin})" : "";
			text.Append(s is null ? $"{name}{from} — not connected yet (connects at the next message)\n"
				: s.Connected ? $"{name}{from} — connected, {s.ToolCount} tool(s): {string.Join(", ", s.ToolNames ?? [])}\n"
				: $"{name}{from} — failed: {s.Error}\n");
		}
		return text.ToString().TrimEnd();
	}

	static async Task<CommandResult> Agents(AgentClient c, CommandContext ctx)
	{
		var parts = ctx.Args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		var argument = parts.Length > 1 ? parts[1] : "";
		var saved = c.Agents.Load();
		switch (parts.Length == 0 ? "" : parts[0].ToLowerInvariant())
		{
			case "":
				var text = new StringBuilder("Built-in: research (reads the web and files), files (also writes files), general or general-purpose (reads, searches the web and writes files), Explore and Plan (only list, search and read files).\n");
				text.Append(saved.Count == 0
					? "No agents of your own. Make one with /agents create, or just say \"create an agent\"."
					: $"{saved.Count} agent(s) of your own and of plugins:\n" + string.Join('\n', saved.Select(a => $"{a.Key} — {a.Value.Description}"
						+ (c.Agents.PluginOrigins.TryGetValue(a.Key, out var plugin) ? $" (plugin {plugin})" : ""))));
				return new CommandResult(text.ToString());
			case "create":
				// The model asks where to save it (this project or every project), drafts the agent and saves it with create_agent.
				return new CommandResult("Starting the agent creator.",
					"Help me create a new helper agent. First ask me with AskUserQuestion where to save it: \"project\" (only this workspace, in .beancode/agents) or \"user\" (every workspace, in ~/.beancode/agents). "
					+ "Then ask what it should do, draft it, and save it with create_agent, passing the scope I chose. " + (argument.Length > 0 ? "What it should do: " + argument : ""),
					Skill: "agent-creator");
			case "edit":
				if (argument.Length == 0)
					return new CommandResult("Usage: /agents edit NAME");
				try
				{
					if (c.Agents.PathOf(argument) is not { } path)
						return new CommandResult($"No agent named \"{argument}\" (the built-in ones have no file). See /agents.");
					return new CommandResult(await OpenInEditorAsync(path, ctx.Cancellation).ConfigureAwait(false));
				}
				catch (ToolArgumentException ex)
				{
					return new CommandResult(ex.Message);
				}
			case "show":
				return new CommandResult(saved.TryGetValue(argument.ToLowerInvariant(), out var definition)
					? $"{argument.ToLowerInvariant()}: {definition.Description}\nTools: {(definition.Tools is { Count: > 0 } t ? string.Join(", ", t) : "every tool of the session except Agent")}\nModel: {definition.Model ?? "the conversation's model"}\n\n{definition.Prompt}"
					: $"No agent named \"{argument}\".");
			case "delete":
				try
				{
					return new CommandResult(c.Agents.Delete(argument) ? $"Deleted agent {argument}." : $"No agent named \"{argument}\" (the built-in ones cannot be deleted).");
				}
				catch (ToolArgumentException ex)
				{
					return new CommandResult(ex.Message);
				}
			default:
				return new CommandResult("Usage: /agents, /agents create, /agents edit NAME, /agents show NAME, /agents delete NAME");
		}
	}

	/// <summary>Splits a command line into words the way a shell does for quotes: spaces separate words, "..." and '...' group them, a backslash escapes the next character outside single quotes (not on Windows, where it is part of a path).</summary>
	internal static List<string> SplitCommandLine(string text)
	{
		var words = new List<string>();
		var current = new StringBuilder();
		var inWord = false;
		char quote = '\0';
		for (var i = 0; i < text.Length; i++)
		{
			var c = text[i];
			if (quote == '\'')
			{
				if (c == '\'')
					quote = '\0';
				else
					current.Append(c);
			}
			else if (c == '\\' && !OperatingSystem.IsWindows() && i + 1 < text.Length && (quote == '"' ? text[i + 1] is '"' or '\\' : true))
				current.Append(text[++i]);
			else if (quote == '"')
			{
				if (c == '"')
					quote = '\0';
				else
					current.Append(c);
			}
			else if (c is '"' or '\'')
			{
				quote = c;
				inWord = true;
			}
			else if (char.IsWhiteSpace(c))
			{
				if (inWord || current.Length > 0)
					words.Add(current.ToString());
				current.Clear();
				inWord = false;
			}
			else
			{
				current.Append(c);
				inWord = true;
			}
			if (current.Length > 0)
				inWord = true;
		}
		if (inWord || current.Length > 0)
			words.Add(current.ToString());
		return words;
	}

	/// <summary>Opens a file in the editor of $VISUAL or $EDITOR and waits for it to close; without one, says where the file is.</summary>
	static async Task<string> OpenInEditorAsync(string path, CancellationToken ct)
	{
		var editor = Environment.GetEnvironmentVariable("VISUAL") is { Length: > 0 } visual ? visual : Environment.GetEnvironmentVariable("EDITOR");
		if (string.IsNullOrWhiteSpace(editor))
			return $"No editor is set (VISUAL or EDITOR). Edit this file yourself: {path}";
		var words = SplitCommandLine(editor);
		if (words.Count == 0)
			return $"No editor is set (VISUAL or EDITOR). Edit this file yourself: {path}";
		var info = new System.Diagnostics.ProcessStartInfo(words[0]) { UseShellExecute = false };
		foreach (var word in words.Skip(1))
			info.ArgumentList.Add(word);
		info.ArgumentList.Add(path);
		try
		{
			using var process = System.Diagnostics.Process.Start(info);
			if (process is not null)
				await process.WaitForExitAsync(ct).ConfigureAwait(false);
		}
		catch (System.ComponentModel.Win32Exception ex)
		{
			return $"Could not start the editor \"{editor}\": {ex.Message}. Edit this file yourself: {path}";
		}
		return $"Edited {path}. The agent is read again at the next message.";
	}

	// ---- skills, memory, tasks, permissions ----

	static string Skills(AgentClient c, string rest)
	{
		var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
		var action = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
		var argument = parts.Length > 1 ? parts[1].Trim() : "";
		switch (action)
		{
			case "":
				return SkillList(c);
			case "show":
				if (c.Skills.Find(argument) is not { } found)
					return $"No skill named \"{argument}\".";
				return $"{found.Skill.Name}{(found.Skill.FilePath is { } file ? $" ({file})" : " (built-in)")}:\n{found.Body}";
			case "add":
				var fields = argument.Split('|', 3, StringSplitOptions.TrimEntries);
				if (fields.Length < 3 || fields.Any(f => f.Length == 0))
					return "Usage: /skills add NAME | DESCRIPTION | INSTRUCTIONS";
				try
				{
					var path = c.Skills.Save(fields[0], fields[1], fields[2], overwrite: false);
					return $"Saved skill /{Path.GetFileName(Path.GetDirectoryName(path))} in {path}.";
				}
				catch (ToolArgumentException ex)
				{
					return "Could not save the skill: " + ex.Message;
				}
			case "delete":
				if (c.Skills.Delete(argument, out var reason))
					return $"Deleted skill {argument}.";
				return reason is null ? $"No skill named \"{argument}\"." : $"Did not delete {argument}: {reason}.";
			default:
				return "Usage: /skills, /skills show NAME, /skills add NAME | DESCRIPTION | INSTRUCTIONS, /skills delete NAME";
		}
	}

	/// <summary>The skills by where they come from, with their files; those hidden by a skill of the same name; and what could not be read.</summary>
	static string SkillList(AgentClient c)
	{
		var list = c.Skills.List();
		if (list.Count == 0)
			return "No skills installed. Add one with /skills add NAME | DESCRIPTION | INSTRUCTIONS, or as .beancode/skills/NAME/SKILL.md.";
		var text = new StringBuilder($"{list.Count} skill(s). Run one with /NAME and a task:");
		foreach (var group in list.GroupBy(s => s.Source).OrderBy(g => g.Key))
		{
			text.Append('\n').Append(group.Key switch
			{
				SkillSource.BuiltIn => "Built-in",
				SkillSource.Plugin => "From plugins (see /plugin)",
				SkillSource.User => $"Yours ({c.Skills.UserFolder})",
				SkillSource.Project => "This project",
				SkillSource.Command => "Commands",
				_ => $"Older skills folder ({c.Skills.Folder}); move them to .beancode/skills",
			}).Append(':');
			foreach (var skill in group)
			{
				var notes = new List<string>();
				if (skill.DisableModelInvocation)
					notes.Add("only you can start it");
				if (!skill.UserInvocable)
					notes.Add("only the model can start it");
				if (c.FindCommandName(skill.Name))
					notes.Add($"shadowed by the built-in /{skill.Name}");
				if (skill.PluginId is { } plugin)
					notes.Add($"plugin {plugin}");
				text.Append($"\n  /{skill.Name}{(skill.ArgumentHint is { } hint ? " " + hint : "")} — {skill.Description}");
				if (notes.Count > 0)
					text.Append($" ({string.Join("; ", notes)})");
				if (skill.FilePath is { } file && group.Key != SkillSource.BuiltIn)
					text.Append($"\n      {file}");
			}
		}
		foreach (var (hidden, winner) in c.Skills.Shadowed())
			text.Append($"\nNot used: {hidden.FilePath} — a skill named {winner.Name} comes first ({winner.FilePath ?? "built-in"}).");
		foreach (var warning in c.Skills.Warnings())
			text.Append($"\nWarning: {warning}");
		return text.ToString();
	}

	static async Task<string> Memory(AgentClient c, CommandContext ctx)
	{
		var rest = ctx.Args;
		await c.WaitForLegacyImportAsync(ctx.Cancellation).ConfigureAwait(false);
		if (rest.StartsWith("add ", StringComparison.OrdinalIgnoreCase))
		{
			var saved = await c.Memory.SendAsync(new SaveMemory(rest[4..].Trim()), ctx.Cancellation).ConfigureAwait(false);
			return saved.Problem ?? $"Saved to memory ({saved.Count} note{(saved.Count == 1 ? "" : "s")}).";
		}
		if (rest.Equals("forget", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("forget ", StringComparison.OrdinalIgnoreCase))
		{
			if (!int.TryParse(rest["forget".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
				return "Usage: /memory forget N";
			var forgotten = await c.Memory.SendAsync(new ForgetMemory(number), ctx.Cancellation).ConfigureAwait(false);
			if (forgotten.Problem is { } problem)
				return problem;
			return forgotten.Forgotten
				? $"Forgot note {number} ({forgotten.Count} note{(forgotten.Count == 1 ? "" : "s")} left)."
				: $"There is no note {number}. /memory lists them; the Nth line is note N.";
		}
		var notes = await c.Memory.SendAsync(new ListMemories(), ctx.Cancellation).ConfigureAwait(false);
		if (notes.Problem is { } listProblem)
			return listProblem;
		return notes.Hits.Count == 0 ? "Memory is empty. Add a note with /memory add TEXT." : $"{notes.Hits.Count} note(s):\n{string.Join('\n', notes.Hits.Select(h => h.Line))}";
	}

	static string Tasks(AgentClient c, string rest)
	{
		if (rest.Equals("clear", StringComparison.OrdinalIgnoreCase))
		{
			c.ClearPlan();
			return "Task list cleared.";
		}
		return c.FormatPlan();
	}

	static string Permissions(AgentClient c, string rest)
	{
		PermissionMode? mode = rest.ToLowerInvariant() switch
		{
			"default" => PermissionMode.Default,
			"edits" => PermissionMode.AcceptEdits,
			"plan" => PermissionMode.Plan,
			"bypass" => PermissionMode.BypassPermissions,
			_ => null,
		};
		if (mode is { } chosen)
			c.PermissionMode = chosen;
		return $"Permission mode: {PermissionModeText.Describe(c.PermissionMode)}\nChange with /permissions default | edits | plan | bypass.";
	}

	// ---- sessions ----

	static string Sessions(AgentClient c)
	{
		var list = c.ListSessions();
		if (list.Count == 0)
			return "No saved conversations yet. They are saved as you chat.";
		return "Saved conversations (newest first):\n" + string.Join('\n', list.Select(s =>
			$"{(s.Id == c.SessionId ? "→ " : "")}{s.Id} — {SessionTitle(s)} · {s.Messages} messages · {s.Saved.LocalDateTime:yyyy-MM-dd HH:mm}"));
	}

	/// <summary>
	/// /sessions: the saved conversations, and, when the client has a <see cref="SessionManager"/>, its linked sessions. <c>list</c> shows the linked sessions alone;
	/// <c>show NAME</c> their last report or dialogue; <c>stop [NAME]</c> stops one (all when no name) and <c>resume NAME</c> continues a stopped one.
	/// </summary>
	static async Task<string> SessionsAsync(AgentClient c, CommandContext ctx)
	{
		var words = ctx.Args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		var verb = words.Length > 0 ? words[0].ToLowerInvariant() : "";
		var name = words.Length > 1 ? words[1] : "";
		if (c._sessions is not SessionManager manager)
			return verb is "list" or "show" or "stop" or "resume" ? "There are no linked sessions here: the app did not turn them on." : Sessions(c);
		try
		{
			switch (verb)
			{
				case "":
					return Sessions(c) + (manager.Sessions.Count > 0 ? "\n\n" + LinkedList(manager) : "");
				case "list":
					return LinkedList(manager);
				case "show":
					return name.Length == 0 ? "Usage: /sessions show NAME" : manager.Show(name) ?? $"There is no linked session '{name}'.\n{LinkedList(manager)}";
				case "stop":
					if (name.Length == 0)
						return await manager.StopAllAsync(ctx.Cancellation).ConfigureAwait(false) is var count and > 0 ? $"Stopped {count} linked session(s)." : "No linked session is working.";
					return await manager.StopAsync(name, ctx.Cancellation).ConfigureAwait(false) ? $"Stopped '{name}'. Its history is kept: /sessions resume {name} continues it." : $"'{name}' is not working or does not exist.";
				case "resume":
					if (name.Length == 0)
						return "Usage: /sessions resume NAME";
					var resumed = await manager.ResumeAsync(name, null, ctx.Cancellation).ConfigureAwait(false);
					return $"Resumed '{resumed.Name}'. Its report arrives as a note.";
				default:
					return "Usage: /sessions [list | show NAME | stop [NAME] | resume NAME]";
			}
		}
		catch (ArgumentException ex)
		{
			return ex.Message;
		}
	}

	/// <summary>One line per linked session: name, status, cost and the first line of its last report; then the cost of the group.</summary>
	static string LinkedList(SessionManager manager)
	{
		var all = manager.Sessions;
		if (all.Count == 0)
			return "No linked sessions. The model starts them with StartSession.";
		var text = new StringBuilder("Linked sessions:\n");
		foreach (var s in all)
		{
			var status = LinkedSessionStore.StatusText(s.Status).Replace('_', ' ');
			var cost = s.Cost is { } usd ? $" · ${usd.ToString("0.0000", CultureInfo.InvariantCulture)}" : "";
			var report = s.LastReport is { Length: > 0 } r ? " — " + SessionStore.Shorten(SessionManager.Plain(r.ReplaceLineEndings(" ")), 100) : "";
			text.Append($"{SessionManager.Plain(s.Name)} ({status}{cost}){report}\n");
		}
		if (manager.GroupCost > 0)
			text.Append($"Total cost: ${manager.GroupCost.ToString("0.0000", CultureInfo.InvariantCulture)}");
		return text.ToString().TrimEnd();
	}

	public static string SessionTitle(SessionInfo s) => s.Title ?? s.Preview ?? "(no title)";

	static string Save(AgentClient c, string name)
	{
		if (string.IsNullOrWhiteSpace(name))
			return "Usage: /save NAME. The conversation is saved as you chat; this gives it a name you can find in /sessions.";
		return c.NameSession(name.Trim()) ? $"Named this conversation \"{name.Trim()}\"." : "Nothing to name yet: say something first, or no session store is set.";
	}

	static string Resume(AgentClient c, string query)
	{
		var all = c.ListSessions();
		if (string.IsNullOrWhiteSpace(query))
			return all.Count == 0 ? "No saved conversations." : "Usage: /resume ID or part of its name.\n" + Sessions(c);
		var exact = all.FirstOrDefault(s => s.Id.Equals(query, StringComparison.OrdinalIgnoreCase));
		var matches = exact is not null ? [exact] : all.Where(s => s.Id.StartsWith(query, StringComparison.OrdinalIgnoreCase)
			|| (s.Title ?? "").Contains(query, StringComparison.OrdinalIgnoreCase) || (s.Preview ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
		if (matches.Count == 0)
			return $"No saved conversation matches \"{query}\". See /sessions.";
		if (matches.Count > 1)
			return $"More than one conversation matches \"{query}\":\n" + string.Join('\n', matches.Select(s => $"{s.Id} — {SessionTitle(s)}"));
		var chosen = matches[0];
		return c.Resume(chosen.Id) ? $"Resumed \"{SessionTitle(chosen)}\" ({chosen.Messages} messages)." : $"Could not open {chosen.Id}.";
	}

	static string Export(AgentClient c)
	{
		var dialogue = c.Transcript;
		if (dialogue.Count == 0)
			return "Nothing to export yet.";
		var text = new StringBuilder($"# Chat exported {DateTime.Now:yyyy-MM-dd HH:mm}\n\n");
		foreach (var message in dialogue)
			text.Append($"**{(message.Role == "user" ? "You" : "Assistant")}:** {message.Text}\n\n");
		var relative = $"exports/chat-{DateTime.Now:yyyyMMdd-HHmmss}.md";
		var full = c.Workspace.Resolve(relative);
		Directory.CreateDirectory(Path.GetDirectoryName(full)!);
		File.WriteAllText(full, text.ToString(), new UTF8Encoding(false));
		return $"Saved {relative} in the workspace. Share it with the share_file tool, or ask the assistant to share {relative}.";
	}

	// ---- schedules, loops, jobs, tool ----

	static string Cron(AgentClient c, string rest)
	{
		var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
		var action = parts.Length > 0 ? parts[0].ToLowerInvariant() : "list";
		var argument = parts.Length > 1 ? parts[1].Trim() : "";
		try
		{
			switch (action)
			{
				case "list":
					return c.FormatSchedule();
				case "add":
				case "at":
					var fields = argument.Split('|', 2, StringSplitOptions.TrimEntries);
					if (fields.Length < 2 || fields[1].Length == 0)
						return "Usage: /cron add MIN HOUR DAY MONTH WEEKDAY | PROMPT   or   /cron at YYYY-MM-DD HH:MM | PROMPT";
					CronJob job;
					if (action == "at")
					{
						if (!DateTime.TryParse(fields[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at))
							return "The date and time could not be read. Example: /cron at 2026-12-31 18:30 | Say happy new year";
						job = c.Cron.Add(fields[1], null, at);
					}
					else
					{
						job = c.Cron.Add(fields[1], fields[0], null);
					}
					return $"Scheduled job {job.Id}. Next run: {CronStore.NextRun(job, DateTime.Now):yyyy-MM-dd HH:mm}. It runs while the app is open; a notification reminds you when it is due.";
				case "delete":
					return c.Cron.Remove(argument) ? $"Deleted job {argument}." : $"No scheduled job {argument}.";
				default:
					return "Usage: /cron list | add ... | at ... | delete ID";
			}
		}
		catch (ArgumentException ex)
		{
			return ex.Message;
		}
	}

	static Task<CommandResult> Loop(AgentClient c, CommandContext ctx)
	{
		var rest = ctx.Args;
		var words = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
		var action = words.Length > 0 ? words[0].ToLowerInvariant() : "list";
		if (action == "list" || words.Length == 0)
		{
			var loops = c.Cron.All().Where(j => j.IsLoop).ToList();
			if (loops.Count == 0)
				return Done("No loops. Start one with /loop 5m PROMPT (every 5 minutes) or /loop PROMPT (the agent picks the time).");
			var text = new StringBuilder($"{loops.Count} loop(s):\n");
			foreach (var job in loops)
			{
				var next = CronStore.NextRun(job, DateTime.Now);
				var how = job.EverySeconds is { } every ? $"every {LoopRun.Describe(TimeSpan.FromSeconds(every))}" : "self-paced";
				text.Append($"{job.Id}: \"{job.Prompt}\" — {how}, next run {next:yyyy-MM-dd HH:mm}, expires {job.ExpiresAt:yyyy-MM-dd HH:mm}\n");
			}
			return Done(text.ToString().TrimEnd());
		}
		if (action == "stop")
		{
			var target = words.Length > 1 ? words[1].Trim() : "";
			if (target.Length == 0)
				return Done("Usage: /loop stop ID, or /loop stop all");
			var ids = target.Equals("all", StringComparison.OrdinalIgnoreCase) ? c.Cron.All().Where(j => j.IsLoop).Select(j => j.Id).ToList() : [target];
			var stopped = c.StopLoops(ids);
			return Done(stopped > 0 ? $"Stopped {stopped} loop(s)." : $"No loop {target}. A run that is going now will not schedule another.");
		}

		if (LoopRequest.Parse(rest) is not { } request || request.Prompt.Length == 0)
			return Done("Usage: /loop 5m PROMPT, /loop PROMPT every 2h, /loop PROMPT (the agent picks the time), /loop list, /loop stop ID.\nThe prompt can be a slash command, for example /loop 10m /doctor.");
		if (request.Prompt.StartsWith("/loop", StringComparison.OrdinalIgnoreCase))
			return Done("A loop cannot start another loop.");

		var expires = DateTime.Now + CronStore.LoopLifetime;
		if (request.Interval is { } interval)
		{
			var job = c.Cron.AddLoop(request.Prompt, interval);
			var loop = new LoopRun(job.Id, job.Prompt, interval, job.ExpiresAt ?? expires);
			return Task.FromResult(new CommandResult(
				$"Loop {job.Id}: runs now, then every {LoopRun.Describe(interval)} while the app is open. It ends {job.ExpiresAt:yyyy-MM-dd HH:mm}. /loop stop {job.Id} ends it sooner.",
				request.Prompt, loop));
		}
		var selfPaced = new LoopRun(CronStore.NewId(), request.Prompt, null, expires);
		return Task.FromResult(new CommandResult(
			$"Loop {selfPaced.Id} (self-paced): runs now; the agent chooses when to run again, or stops. It ends {expires:yyyy-MM-dd HH:mm}.",
			request.Prompt, selfPaced));

		static Task<CommandResult> Done(string text) => Task.FromResult(new CommandResult(text));
	}

	static string Jobs(AgentClient c, string rest)
	{
		if (rest.StartsWith("stop ", StringComparison.OrdinalIgnoreCase))
		{
			var id = rest[5..].Trim();
			return c.Jobs.Stop(id) ? $"Stopped job {id}." : $"Job {id} is not running.";
		}
		return c.FormatJobs();
	}

	static async Task<string> Tool(AgentClient c, CommandContext ctx)
	{
		var rest = ctx.Args;
		var space = rest.IndexOf(' ');
		var toolName = (space < 0 ? rest : rest[..space]).Trim();
		var json = space < 0 ? "{}" : rest[(space + 1)..].Trim();
		if (toolName.Length == 0)
			return "Usage: /tool NAME {\"argument\":\"value\"}. Calls one built-in tool without the model, also one that is not offered to the model; a tool that is disallowed in this chat cannot be called.";
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Cancellation);
		cts.CancelAfter(TimeSpan.FromMinutes(2));
		try
		{
			var text = await c.CallToolAsync(toolName, json, cts.Token).ConfigureAwait(false);
			if (text is null)
				return $"There is no tool named \"{toolName}\" that this chat may call. Tools: {string.Join(", ", AgentClient.BuiltInTools.Select(t => t.Name).Where(c.IsToolCallable))}";
			return text.Length > 3_000 ? text[..3_000] + "…" : text;
		}
		catch (System.Text.Json.JsonException)
		{
			return "The arguments are not valid JSON. Example: /tool Read {\"path\":\"notes.md\"}";
		}
		catch (Exception ex)
		{
			return $"{toolName} failed: {ex.GetBaseException().Message}";
		}
	}
}
