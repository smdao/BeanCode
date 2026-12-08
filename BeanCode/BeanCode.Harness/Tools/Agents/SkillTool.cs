using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>A skill could not be started: a shell command it runs first was refused or failed, or it needs a shell this session does not have.</summary>
internal sealed class SkillFailedException(string message) : Exception(message);

/// <summary>
/// The Skill tool and the steps every start of a skill goes through, whether the model starts it or the person types <c>/name</c>, as in
/// Claude Code: the variables (<c>${BEANCODE_SKILL_DIR}</c>, also spelled <c>${CLAUDE_SKILL_DIR}</c>…) and arguments are filled in, the shell
/// commands (<c>!`command`</c>) run and are replaced by their output, and the text starts with the skill's folder so the model can open the
/// files next to it.
/// </summary>
internal static class SkillTool
{
	const int MaxDescriptionChars = 1_536;
	const double BudgetShare = 0.01;
	const int CharsPerToken = 4;
	const string BudgetVariable = "BEANCODE_SKILL_LISTING_BUDGET";

	/// <summary>Up to this length, a skill the user started comes back whole when the model calls Skill for it again (about 500 tokens).</summary>
	const int RepeatChars = 2_000;

	/// <summary>The Skill tool. Its description lists the skills the model may start, within the budget Claude Code uses (1% of the window).</summary>
	public static AIFunction Create(AgentRun run, ToolServices services)
	{
		var listing = Listing(services);
		return new ToolFunction(
			ToolNames.Skill,
			"Start a skill: step-by-step instructions for a kind of task, which you then follow. When a request fits a skill's name or description, call this before you start the task. " +
			"The text that comes back is the skill's instructions; the files it names are in its folder. " +
			"A skill the user started with /name is already in their message: follow it there and do not call this for it." +
			(listing.Length == 0 ? " No skills are installed." : "\n\nThe following skills are available:\n" + listing),
			"""
			{"type":"object","properties":{
			 "skill":{"type":"string","description":"The skill's name, as listed"},
			 "args":{"type":"string","description":"What the skill should work on (the text the user gave with it); leave out when there is nothing"},
			 "offset":{"type":"integer","description":"Character position to continue reading a long skill from. Default 0"}},
			 "required":["skill"]}
			""",
			async (args, ct) => await InvokeAsync(args, run, services, ct).ConfigureAwait(false));
	}

	/// <summary>The skill a Skill call names (by <c>skill</c>, or <c>name</c> as earlier versions called it), or null.</summary>
	static Skill? Named(ToolArgs args, ToolServices services) =>
		(args.String("skill") ?? args.String("name")) is { Length: > 0 } name ? services.Skills.Find(name.Trim().TrimStart('/'))?.Skill : null;

	/// <summary>
	/// True when this call must ask "Execute skill" first, as in Claude Code: the skill changes which tools run without asking (it declares
	/// <c>allowed-tools</c>, <c>disallowed-tools</c>, <c>hooks</c> or <c>shell</c>) and no <c>Skill(name)</c> rule allows it. A long skill that was
	/// already started in this run is not asked about again when the model reads on.
	/// </summary>
	public static bool NeedsConfirmation(ToolArgs args, AgentRun run, ToolServices services)
	{
		if (Named(args, services) is not { NeedsConfirmation: true } skill || services.SkillRule?.Invoke(skill.Name) is not null || run.UserStartedSkills.ContainsKey(skill.Name))
			return false;
		return args.Int("offset", 0, 0, int.MaxValue) == 0 || !run.PreparedSkills.ContainsKey(Key(skill, Arguments(args)));
	}

	/// <summary>The question asked before a skill runs.</summary>
	public static string ConfirmationTitle(ToolArgs args) => $"Execute skill: {(args.String("skill") ?? args.String("name") ?? "").Trim().TrimStart('/')}";

	static string? Arguments(ToolArgs args) => args.Element("args") is null ? null : args.String("args") ?? "";

	static string Key(Skill skill, string? arguments) => skill.Name.ToLowerInvariant() + "\0" + (arguments ?? "\u0001");

	static async Task<string> InvokeAsync(ToolArgs args, AgentRun run, ToolServices services, CancellationToken ct)
	{
		var name = (args.String("skill") ?? args.String("name") ?? "").Trim().TrimStart('/');
		if (name.Length == 0)
			return "Error: 'skill' is required: the name of a skill from the list.";
		if (services.Skills.Find(name) is not { } found)
			return $"Error: unknown skill '{name}'. Available: {string.Join(", ", Offered(services).Select(s => s.Name))}";
		var skill = found.Skill;
		// The person started it with /name in this message: its instructions (or its helper's report) are already there. Starting it again would
		// ask "Execute skill" a second time, send the whole text again and, with the model's own args, run it on different words.
		// A short skill's text comes back as the user's start filled it in, for a small model that went looking for it instead of reading on.
		if (run.UserStartedSkills.TryGetValue(skill.Name, out var started))
			return started is null
				? $"The skill \"{skill.Name}\" already ran: the user started it with /{skill.Name} and its helper's report is in the user's message. Use that report; do not call Skill for it again."
				: started.Length <= RepeatChars
					? $"The skill \"{skill.Name}\" is already started: the user started it with /{skill.Name}. Do not call Skill for it again. Do these instructions now, with the user's words already filled in:\n\n{started}"
					: $"The skill \"{skill.Name}\" is already started: the user started it with /{skill.Name} and its instructions are already in this conversation. Follow them now; do not call Skill for it again.";
		if (skill.DisableModelInvocation)
			return $"Error: the skill '{skill.Name}' can only be started by the user with /{skill.Name}.";
		if (services.SkillRule?.Invoke(skill.Name) == false)
			return $"Error: the skill '{skill.Name}' is blocked by a permission rule.";
		var arguments = Arguments(args);
		var offset = args.Int("offset", 0, 0, int.MaxValue);
		var key = Key(skill, arguments);
		if (offset == 0 || !run.PreparedSkills.TryGetValue(key, out var text))
		{
			// context: fork runs the skill in a helper with its own window; this conversation gets the helper's report.
			if (skill.Context == "fork" && services.IsEnabled(ToolNames.Agent) && ToolTable.CreateByName(ToolNames.Agent, run, services) is { } agent)
			{
				string prompt;
				try
				{
					prompt = await PrepareAsync(skill, found.Body, arguments, run, services, ct).ConfigureAwait(false);
				}
				catch (SkillFailedException e)
				{
					return "Error: " + e.Message;
				}
				Started(skill, prompt, run, services);
				var helperArgs = new Dictionary<string, object?> { ["prompt"] = prompt, ["description"] = $"Skill {skill.Name}", ["subagent_type"] = skill.Agent ?? "general-purpose" };
				if (skill.Model is { Length: > 0 } model && !model.Equals("inherit", StringComparison.OrdinalIgnoreCase))
					helperArgs["model"] = model;
				var report = await agent.InvokeAsync(new AIFunctionArguments(helperArgs), ct).ConfigureAwait(false);
				return $"Skill \"{skill.Name}\" completed (forked execution).\n\nResult:\n{report as string ?? report?.ToString()}";
			}
			try
			{
				text = await PrepareAsync(skill, found.Body, arguments, run, services, ct).ConfigureAwait(false);
			}
			catch (SkillFailedException e)
			{
				return "Error: " + e.Message;
			}
			run.PreparedSkills[key] = text;
			Started(skill, text, run, services);
			Grant(skill, run, services);
		}
		if (offset >= text.Length && text.Length > 0)
			return $"Error: offset {offset} is past the end of the skill ({text.Length} chars)";
		// A long skill is read in pieces of a quarter of the window (3,000 characters at least, as for the 4K on-device model).
		var chunk = Math.Clamp((services.ContextTokens?.Invoke() ?? 32_000) * CharsPerToken / 4, 3_000, 60_000);
		var end = Math.Min(text.Length, offset + chunk);
		var result = new StringBuilder(offset == 0 ? $"Launching skill: {skill.Name}\n\n" : $"Skill \"{skill.Name}\" (chars {offset}–{end} of {text.Length}):\n");
		result.Append(text, offset, end - offset);
		if (end < text.Length)
			result.Append($"\n[{text.Length - end} more chars — call Skill with skill=\"{skill.Name}\" and offset={end}]");
		return result.ToString();
	}

	/// <summary>Records the start: the usage count, and the text the conversation keeps for after a compaction.</summary>
	static void Started(Skill skill, string text, AgentRun run, ToolServices services)
	{
		services.Skills.RecordUse(skill.Name);
		services.SkillInvoked?.Invoke(skill.Name, text);
	}

	/// <summary>The skill's allowed-tools and disallowed-tools apply to the rest of this run (one query).</summary>
	public static void Grant(Skill skill, AgentRun run, ToolServices services)
	{
		var variables = Variables(skill, run, services);
		run.SkillGrants.Allow(skill.AllowedTools.Select(rule => SkillText.Variables(rule, variables)));
		run.SkillGrants.Block(skill.DisallowedTools);
	}

	static Dictionary<string, string> Variables(Skill skill, AgentRun run, ToolServices services)
	{
		var values = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["SESSION_ID"] = run.SessionId ?? "",
			["PROJECT_DIR"] = services.Workspace.Root,
		};
		if (skill.Directory is { } folder)
			values["SKILL_DIR"] = folder;
		// A plugin's skill also has the plugin's folder and its data folder, which is made when it is first needed (as in Claude Code).
		if (skill.PluginRoot is { } root)
			values["PLUGIN_ROOT"] = root;
		if (skill.PluginData is { } data)
		{
			try
			{
				Directory.CreateDirectory(data);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
			}
			values["PLUGIN_DATA"] = data;
		}
		return values;
	}

	/// <summary>
	/// The text the model gets for a start of the skill: the folder line, then the instructions with the variables and arguments filled in and
	/// the shell commands run. <paramref name="arguments"/> null (the model gave none) fills in no arguments at all, as in Claude Code.
	/// </summary>
	/// <exception cref="SkillFailedException">A shell command was refused or failed, or there is no shell.</exception>
	public static async Task<string> PrepareAsync(Skill skill, string body, string? arguments, AgentRun run, ToolServices services, CancellationToken ct)
	{
		var text = SkillText.Variables(body, Variables(skill, run, services));
		var runsCommands = SkillText.ShellBlocks(text).Count > 0;
		try
		{
			text = SkillText.Expand(text, arguments, skill.ArgumentNames, neutralizeShell: runsCommands);
		}
		catch (ArgumentException e)
		{
			throw new SkillFailedException(e.Message);
		}
		if (runsCommands)
		{
			// The allowed-tools of the skill already cover its own commands, as in Claude Code.
			Grant(skill, run, services);
			text = await RunCommandsAsync(skill, text, run, services, ct).ConfigureAwait(false);
		}
		var header = skill.Directory is { } folder ? $"Base directory for this skill: {folder}\n\n" : "";
		return header + text + Resources(skill);
	}

	/// <summary>The other files in the skill's folder, by full path, so the model can open the ones it needs.</summary>
	static string Resources(Skill skill)
	{
		if (skill.Directory is not { } folder || skill.FilePath is not { } main)
			return "";
		try
		{
			var others = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
				.Where(f => !f.Equals(main, StringComparison.Ordinal) && !Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.')))
				.Order(StringComparer.Ordinal)
				.Take(20)
				.ToList();
			return others.Count == 0 ? "" : $"\n\nThis skill has more files; read the ones you need with Read: {string.Join(", ", others)}";
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return "";
		}
	}

	/// <summary>Runs the skill's shell commands in order, each asked about like run_shell_command, and puts each one's output in its place.</summary>
	static async Task<string> RunCommandsAsync(Skill skill, string text, AgentRun run, ToolServices services, CancellationToken ct)
	{
		foreach (var block in SkillText.ShellBlocks(text))
		{
			if (block.Command.Contains('\r'))
				throw new SkillFailedException($"No shell command in the skill \"{skill.Name}\" was run, because a command holds a carriage return (CR LF line endings). Save the skill file with LF line endings.");
			var output = await RunCommandAsync(skill, block, run, services, ct).ConfigureAwait(false);
			text = text.Replace(block.Raw, output, StringComparison.Ordinal);
		}
		return text;
	}

	static async Task<string> RunCommandAsync(Skill skill, SkillText.ShellBlock block, AgentRun run, ToolServices services, CancellationToken ct)
	{
#if BEANCODE_SHELL
		if (!services.ShellCommands || ToolTable.CreateByName(BeanCode.Shell.ShellTool.Name, run, services) is not InstrumentedTool shell)
			throw new SkillFailedException($"The skill \"{skill.Name}\" runs shell commands (\"{block.Raw}\"), which need a shell, and this BeanCode session has none.");
		var call = await shell.PrepareAsync(new JsonObject { ["command"] = block.Command }, ct).ConfigureAwait(false);
		if (call.Blocked is null && call.NeedsApproval)
			await shell.AskAsync(call, ct).ConfigureAwait(false);
		if ((call.Declined ?? call.Blocked) is { } refused)
		{
			run.Emit(new ToolCompleted(call.CallId, shell.Name, call.Summary, false, refused, 0, call.Clock.Elapsed, ""));
			throw new SkillFailedException($"Shell command permission check failed for pattern \"{block.Raw}\": {refused}");
		}
		var executor = services.ShellExecutor ?? new BeanCode.Shell.ProcessShellExecutor();
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Token);
		timeout.CancelAfter(TimeSpan.FromSeconds(BeanCode.Shell.ShellTool.DefaultTimeoutSeconds));
		var command = (call.ApprovedInput?["command"] as JsonValue)?.GetValue<string>() ?? block.Command;
		var result = await executor.ExecuteAsync(new Core.Tools.ShellExecutionRequest(command, services.Workspace.Root), timeout.Token).ConfigureAwait(false);
		ct.ThrowIfCancellationRequested();
		// What a command prints comes from outside, as with run_shell_command: changes after it ask again.
		run.MarkUntrustedContent();
		var output = result.Output.Trim();
		var limit = (int)(run.Options.MaxToolResultChars * run.ToolResultScale);
		if (limit > 0 && output.Length > limit)
			output = output[..limit] + $"\n[output cut after {limit:N0} of {result.Output.Length:N0} characters]";
		var ok = result.Error is null && !result.Aborted && result.ExitCode == 0;
		run.Emit(new ToolCompleted(call.CallId, shell.Name, call.Summary, ok, ok ? null : $"exit code {result.ExitCode?.ToString() ?? result.Signal ?? "unknown"}", output.Length, call.Clock.Elapsed, output.Length <= 600 ? output : output[..600] + "…"));
		if (result.Error is { } error)
			throw new SkillFailedException($"Shell command failed for pattern \"{block.Raw}\": the command could not start: {error}");
		if (result.Aborted)
			throw new SkillFailedException($"Shell command failed for pattern \"{block.Raw}\": it ran longer than {BeanCode.Shell.ShellTool.DefaultTimeoutSeconds} s and was stopped.");
		if (result.ExitCode != 0)
			throw new SkillFailedException($"Shell command failed for pattern \"{block.Raw}\": {output}");
		return output;
#else
		_ = run;
		_ = services;
		_ = ct;
		await Task.CompletedTask.ConfigureAwait(false);
		throw new SkillFailedException($"The skill \"{skill.Name}\" runs shell commands (\"{block.Raw}\"), which need a shell, and this BeanCode build has none.");
#endif
	}

	/// <summary>The skills the model may start: not the ones only the person may start, and not the ones a <c>Skill(name)</c> rule blocks.</summary>
	public static IReadOnlyList<Skill> Offered(ToolServices services) =>
		[.. services.Skills.List().Where(s => !s.DisableModelInvocation && services.SkillRule?.Invoke(s.Name) != false)];

	/// <summary>
	/// The list of skills for the model, as Claude Code writes it: <c>- name: description - when to use</c>, each description at most 1,536 characters.
	/// When the whole list is longer than the budget (1% of the window, at 4 characters a token), the built-in skills keep their descriptions,
	/// the others keep theirs in order of use (most used, recently, first) while they fit, and the rest are listed by name only.
	/// </summary>
	public static string Listing(ToolServices services, int? budgetChars = null)
	{
		var (lines, shortened) = Lines(services, budgetChars);
		if (lines.Count == 0)
			return "";
		return string.Join('\n', lines.Select(l => l.Line)) + (shortened
			? "\nThis list is shortened to save room: a skill shown by name only, or with a description ending in …, is still whole. When a request fits a skill's name or what is shown of its description, use the skill."
			: "");
	}

	/// <summary>Each skill's line in the model's list (<see cref="Listing"/>), by name; a skill the model is not told about has none.</summary>
	public static IReadOnlyDictionary<string, string> ListedLines(ToolServices services) =>
		Lines(services, null).Lines.ToDictionary(l => l.Skill.Name, l => l.Line, StringComparer.OrdinalIgnoreCase);

	static (List<(Skill Skill, string Line)> Lines, bool Shortened) Lines(ToolServices services, int? budgetChars)
	{
		var skills = Offered(services);
		if (skills.Count == 0)
			return ([], false);
		var budget = budgetChars ?? Budget(services);
		var full = skills.Select(s => $"- {s.Name}: {Description(s)}").ToList();
		var names = skills.Select(s => $"- {s.Name}").ToList();
		if (full.Sum(l => l.Length) + full.Count - 1 <= budget)
			return ([.. skills.Select((s, i) => (s, full[i]))], false);
		var keep = new bool[skills.Count];
		var used = 0;
		for (var i = 0; i < skills.Count; i++)
		{
			keep[i] = skills[i].BuiltIn;
			used += (keep[i] ? full[i] : names[i]).Length + 1;
		}
		var room = budget - used;
		foreach (var i in Enumerable.Range(0, skills.Count).Where(i => !keep[i]).OrderByDescending(i => services.Skills.Usage.Score(skills[i].Name)).ThenBy(i => i))
		{
			var extra = full[i].Length - names[i].Length;
			if (extra > room)
				continue;
			keep[i] = true;
			room -= extra;
		}
		return ([.. skills.Select((s, i) => (s, keep[i] ? full[i] : names[i]))], true);
	}

	static string Description(Skill skill)
	{
		var text = (skill.WhenToUse is { Length: > 0 } when ? $"{skill.Description} - {when}" : skill.Description).ReplaceLineEndings(" ").Trim();
		return text.Length > MaxDescriptionChars ? text[..(MaxDescriptionChars - 1)] + "…" : text;
	}

	static int Budget(ToolServices services)
	{
		if (int.TryParse(Environment.GetEnvironmentVariable(BudgetVariable), out var chars) && chars > 0)
			return chars;
		var tokens = services.ContextTokens?.Invoke() ?? 200_000;
		return Math.Max(1, (int)(tokens * CharsPerToken * BudgetShare));
	}

	public static AIFunction CreateList(ToolServices services) => new ToolFunction(
		"list_skills",
		"List the installed skills with their descriptions. Start one with Skill.",
		"""{"type":"object","properties":{}}""",
		(_, _) =>
		{
			var skills = Offered(services);
			return Task.FromResult(skills.Count == 0
				? "No skills are installed."
				: $"{skills.Count} skill(s):\n" + string.Join('\n', skills.Select(s => $"{s.Name}{(s.BuiltIn ? " (built-in)" : "")}: {Description(s)}")));
		});
}
