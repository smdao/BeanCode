using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// REQ-002: skills found, listed, started and kept the way Claude Code does it, in BeanCode's own folders. Each test has a repository
/// (with a .git folder, so the search for project skills stops there) and a folder of the person's own (the user's BeanCode folder).
/// </summary>
public sealed class SkillsTests : IDisposable
{
	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-skills-test-" + Guid.NewGuid().ToString("N"));

	public SkillsTests()
	{
		Directory.CreateDirectory(Path.Combine(Repo, ".git"));
		Directory.CreateDirectory(Home);
	}

	public void Dispose()
	{
		try
		{
			Directory.Delete(_root, true);
		}
		catch (IOException)
		{
		}
	}

	string Repo => Path.Combine(_root, "repo");

	string Home => Path.Combine(_root, "home");

	string ProjectSkills => Path.Combine(Repo, ".beancode", "skills");

	string UserSkills => Path.Combine(Home, "skills");

	static string WriteSkill(string skillsFolder, string name, string text)
	{
		var folder = Path.Combine(skillsFolder, name);
		Directory.CreateDirectory(folder);
		File.WriteAllText(Path.Combine(folder, "SKILL.md"), text);
		return folder;
	}

	SkillLibrary Library(bool project = true, bool legacy = false, string? workspace = null)
	{
		var library = new SkillLibrary(new Workspace(workspace ?? Repo), new SkillSourcesOptions { UserDirectory = Home, ProjectSkills = project, LegacyWorkspaceFolder = legacy });
		library.EnsureLoadedAsync().GetAwaiter().GetResult();
		return library;
	}

	AgentClient Client(IChatClient chat, PermissionMode mode = PermissionMode.BypassPermissions, IReadOnlyList<string>? allowed = null, IReadOnlyList<string>? disallowed = null,
		CanUseToolCallback? canUseTool = null, bool shell = false, FakeShellExecutor? executor = null, SessionStore? sessions = null, bool projectSkills = true, int? contextTokens = null) =>
		new(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = Path.Combine(_root, "data"),
			WorkspacePath = Repo,
			PermissionMode = mode,
			AllowedTools = allowed ?? [],
			DisallowedTools = disallowed ?? [],
			CanUseTool = canUseTool,
			ShellCommands = shell,
			ShellExecutor = executor,
			SessionStore = sessions,
			PersistSessions = sessions is not null,
			SkillSources = new SkillSourcesOptions { UserDirectory = Home, ProjectSkills = projectSkills, LegacyWorkspaceFolder = projectSkills },
			Runtime = new AgentOptions { RouteToolsByRequest = false, ContextTokens = contextTokens ?? 32_000 },
		});

	static async Task<List<AgentMessage>> Ask(AgentClient client, string prompt)
	{
		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync(prompt))
			messages.Add(message);
		return messages;
	}

	static string UserText(List<ChatMessage> call) => string.Join("\n---\n", call.Where(m => m.Role == ChatRole.User).Select(m => m.Text));

	static string ToolResults(List<ChatMessage> call) =>
		string.Join("\n---\n", call.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? ""));

	static string SkillToolDescription(ChatOptions? options) =>
		options?.Tools?.OfType<AIFunction>().FirstOrDefault(t => t.Name == ToolNames.Skill)?.Description ?? "";

	static Func<ChatOptions?, IList<AIContent>> Call(string id, string tool, Dictionary<string, object?> arguments) => _ => [new FunctionCallContent(id, tool, arguments)];

	static Func<ChatOptions?, IList<AIContent>> Say(string text) => _ => [new TextContent(text)];

	// ---- front matter ----

	[Fact]
	public void Front_matter_reads_folded_and_literal_text_quotes_lists_and_keeps_deeper_structures_as_blocks()
	{
		var front = Frontmatter.Parse("""
			---
			name: "Deploy: the app"
			description: >
			  Deploys the app
			  to staging.
			when_to_use: Use when: the user says ship # really
			allowed-tools:
			  - Read
			  - Bash(git status:*)
			arguments: [env, version]
			disable-model-invocation: yes
			notes: |
			  line one
			  line two
			hooks:
			  PreToolUse:
			    - matcher: Bash
			---
			# Deploy

			Run it.
			""");

		Assert.Null(front.Error);
		Assert.Equal("Deploy: the app", front.String("name"));
		Assert.Equal("Deploys the app to staging.\n", front.String("description"));
		Assert.Equal("Use when: the user says ship # really", front.String("when_to_use"));
		Assert.Equal(["Read", "Bash(git status:*)"], front.List("allowed-tools"));
		Assert.Equal(["env", "version"], front.List("arguments"));
		Assert.True(front.Bool("disable-model-invocation"));
		Assert.Equal("line one\nline two\n", front.String("notes"));
		Assert.IsType<FrontmatterBlock>(front.Values["hooks"]);
		Assert.True(front.HasValue("hooks"));
		Assert.Equal("# Deploy\n\nRun it.", front.Body);
	}

	[Fact]
	public void Front_matter_that_cannot_be_read_is_dropped_with_its_reason_and_the_body_is_kept()
	{
		var front = Frontmatter.Parse("---\ndescription: \"not closed\n---\nBody text.");

		Assert.NotNull(front.Error);
		Assert.Empty(front.Values);
		Assert.Equal("Body text.", front.Body);
	}

	// ---- finding skills ----

	[Fact]
	public void Skills_are_found_by_folder_name_in_the_persons_folder_and_the_projects_and_the_person_wins_a_tie()
	{
		WriteSkill(UserSkills, "deploy", "---\nname: Deploy app\ndescription: Mine\n---\nmine");
		WriteSkill(ProjectSkills, "deploy", "---\ndescription: The project's\n---\ntheirs");
		WriteSkill(ProjectSkills, "MySkill", "---\ndescription: Upper case\n---\nx");
		// Claude Code's folders are not BeanCode's: a skill there is not read.
		WriteSkill(Path.Combine(Repo, ".claude", "skills"), "claude-only", "---\ndescription: Claude's\n---\nx");

		var library = Library();

		var deploy = library.Find("deploy")!.Value;
		Assert.Equal("deploy", deploy.Skill.Name);
		Assert.Equal("Deploy app", deploy.Skill.DisplayName);
		Assert.Equal(SkillSource.User, deploy.Skill.Source);
		Assert.Equal("mine", deploy.Body);
		Assert.Equal(deploy.Skill, library.List().Single(s => s.Name == "deploy"));
		Assert.Contains(library.Shadowed(), s => s.Hidden.Source == SkillSource.Project && s.Winner.Source == SkillSource.User);
		Assert.NotNull(library.Find("myskill"));
		Assert.Null(library.Find("claude-only"));
	}

	[Fact]
	public void A_built_in_skill_wins_over_a_file_of_the_same_name_in_the_list_and_when_started()
	{
		WriteSkill(ProjectSkills, "ship", "---\ndescription: Not the built-in one\n---\nx");

		var library = Library();

		Assert.True(library.Find("ship")!.Value.Skill.BuiltIn);
		Assert.True(library.List().Single(s => s.Name == "ship").BuiltIn);
	}

	[Fact]
	public void Project_skills_stop_at_the_root_of_the_repository_and_are_not_read_when_the_folder_is_not_trusted()
	{
		WriteSkill(Path.Combine(_root, ".beancode", "skills"), "above-the-repo", "---\ndescription: x\n---\nx");
		var sub = Path.Combine(Repo, "app");
		Directory.CreateDirectory(sub);
		WriteSkill(ProjectSkills, "from-repo-root", "---\ndescription: x\n---\nx");
		WriteSkill(UserSkills, "personal", "---\ndescription: x\n---\nx");

		var trusted = Library(workspace: sub);
		var untrusted = Library(project: false, workspace: sub);

		Assert.NotNull(trusted.Find("from-repo-root"));
		Assert.Null(trusted.Find("above-the-repo"));
		Assert.Null(untrusted.Find("from-repo-root"));
		Assert.NotNull(untrusted.Find("personal"));
	}

	[Fact]
	public void Without_sources_only_the_built_in_skills_and_the_older_skills_folder_are_read_as_before()
	{
		File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Repo, "skills")).FullName, "old.md"), "---\ndescription: Old one\n---\nold");
		WriteSkill(UserSkills, "personal", "---\ndescription: x\n---\nx");
		var library = new SkillLibrary(new Workspace(Repo));
		library.EnsureLoadedAsync().GetAwaiter().GetResult();

		Assert.Equal(SkillSource.Legacy, library.Find("old")!.Value.Skill.Source);
		Assert.Null(library.Find("personal"));
		Assert.Contains(library.List(), s => s.BuiltIn);
	}

	[Fact]
	public void A_linked_skill_folder_is_followed_a_bad_name_and_a_huge_file_are_skipped_with_a_warning()
	{
		var elsewhere = WriteSkill(Path.Combine(_root, "elsewhere"), "linked", "---\ndescription: Linked in\n---\nlinked");
		Directory.CreateDirectory(UserSkills);
		Directory.CreateSymbolicLink(Path.Combine(UserSkills, "linked"), elsewhere);
		WriteSkill(ProjectSkills, "bad<name", "---\ndescription: x\n---\nx");
		WriteSkill(ProjectSkills, "huge", "---\ndescription: x\n---\n" + new string('x', 1_000_001));

		var library = Library();

		Assert.Equal("Linked in", library.Find("linked")!.Value.Skill.Description);
		Assert.Null(library.Find("bad<name"));
		Assert.Null(library.Find("huge"));
		Assert.Contains(library.Warnings(), w => w.Contains("bad<name", StringComparison.Ordinal));
		Assert.Contains(library.Warnings(), w => w.Contains("huge", StringComparison.Ordinal));
		Assert.False(library.Delete("linked", out var reason));
		Assert.Contains("link", reason);
		Assert.True(File.Exists(Path.Combine(elsewhere, "SKILL.md")));
	}

	[Fact]
	public void Command_files_are_skills_named_by_their_path_and_a_missing_description_comes_from_the_first_paragraph()
	{
		var commands = Directory.CreateDirectory(Path.Combine(Repo, ".beancode", "commands", "git")).FullName;
		File.WriteAllText(Path.Combine(commands, "tidy.md"), "# Tidy\n\nCleans up the branch\nbefore review.\n\nMore text.");

		var skill = Library().Find("git:tidy")!.Value.Skill;

		Assert.Equal(SkillSource.Command, skill.Source);
		Assert.Equal("Cleans up the branch before review.", skill.Description);
	}

	// ---- arguments and shell blocks ----

	[Fact]
	public void Arguments_are_filled_in_as_Claude_Code_does()
	{
		Assert.Equal("a / b c / b c / $5 / $1 / all: a \"b c\"", SkillText.Expand("$0 / $1 / $ARGUMENTS[1] / $5 / \\$1 / all: $ARGUMENTS", "a \"b c\""));
		Assert.Equal("Do it.\nARGUMENTS: x y", SkillText.Expand("Do it.", "x y"));
		Assert.Equal("Do it.", SkillText.Expand("Do it.", ""));
		Assert.Equal("$ARGUMENTS stays", SkillText.Expand("$ARGUMENTS stays", null));
		Assert.Equal("to prod at 2", SkillText.Expand("to $env at $version", "prod 2", ["env", "version"]));
		// A value is never filled in again.
		Assert.Equal("say $1", SkillText.Expand("say $0", "$1 x"));
		Assert.Equal("run \\! `rm x`", SkillText.Expand("run $ARGUMENTS", "!`rm x`", neutralizeShell: true));
	}

	[Fact]
	public void Shell_blocks_are_found_after_a_space_or_in_a_fence_but_not_inside_other_code()
	{
		var blocks = SkillText.ShellBlocks("Status:\n!`git status`\nNot `a !`b`` here\n```!\nls -la\n```");

		Assert.Equal(["git status", "ls -la"], blocks.Select(b => b.Command));
	}

	// ---- what a skill allows ----

	[Fact]
	public void Allowed_tools_rules_allow_matching_calls_only_and_split_compound_shell_commands()
	{
		var grants = new SkillGrants();
		grants.Allow(["Bash(git status:*)", "Read(./docs/**)"]);

		bool Shell(string command) => grants.Allows("run_shell_command", new JsonObject { ["command"] = command }, Repo);

		Assert.True(Shell("git status -s"));
		Assert.False(Shell("git push"));
		Assert.False(Shell("git status && rm -rf x"));
		Assert.False(Shell("git status $(rm x)"));
		Assert.True(grants.Allows("Read", new JsonObject { ["file_path"] = "docs/a.md" }, Repo));
		Assert.False(grants.Allows("Read", new JsonObject { ["file_path"] = "src/a.cs" }, Repo));
		Assert.False(grants.Allows("Write", new JsonObject { ["file_path"] = "docs/a.md" }, Repo));
	}

	// ---- the model's list ----

	[Fact]
	public void When_the_list_does_not_fit_built_in_skills_and_the_most_used_ones_keep_their_descriptions()
	{
		for (var i = 0; i < 30; i++)
			WriteSkill(UserSkills, $"skill-{i:00}", $"---\ndescription: {new string('d', 200)}\n---\nx");
		var client = Client(new ScriptedModelChat(Say("ok")));
		client.EnsureReadyAsync().GetAwaiter().GetResult();
		client.Skills.RecordUse("skill-07");

		var listing = Harness.Tools.SkillTool.Listing(client._services, budgetChars: 1_500);

		Assert.Contains("- skill-07: ddd", listing);
		Assert.Contains("\n- skill-20\n", listing);
		Assert.Contains("- ship: ", listing);
		Assert.Contains("This list is shortened", listing);
	}

	// ---- starting a skill ----

	[Fact]
	public async Task Slash_name_fills_in_the_arguments_and_folder_keeps_the_skill_for_the_next_message_and_shows_only_the_words()
	{
		var folder = WriteSkill(ProjectSkills, "greet", "---\ndescription: >\n  Says hello\n  to someone.\n---\nSay hello to $ARGUMENTS. Notes: ${CLAUDE_SKILL_DIR}/notes.md");
		var chat = new ScriptedModelChat(Say("Hello Ann."), Say("Hello Bob."));
		var sessions = new SessionStore(Path.Combine(_root, "sessions"));
		await using var client = Client(chat, sessions: sessions);

		await Ask(client, "/greet Ann");
		await Ask(client, "And Bob?");

		Assert.Equal("Says hello to someone.", client.Skills.Find("greet")!.Value.Skill.Description);
		Assert.Contains("Say hello to Ann.", UserText(chat.Calls[0]));
		Assert.Contains($"Base directory for this skill: {folder}", UserText(chat.Calls[0]));
		Assert.Contains($"{folder}/notes.md", UserText(chat.Calls[0]));
		// The skill stays in the conversation the model gets, as in Claude Code.
		Assert.Contains("Say hello to Ann.", UserText(chat.Calls[1]));
		Assert.Equal(["Ann", "Hello Ann.", "And Bob?", "Hello Bob."], client.Transcript.Select(m => m.Text));

		// The saved session keeps it too: opened again, the model has it and the transcript still shows only the words.
		var saved = sessions.Load(client.SessionId)!;
		Assert.Contains("Say hello to Ann.", saved.Messages[0].Text);
		await using var again = Client(new ScriptedModelChat(Say("ok")));
		again.Resume(saved);
		Assert.Equal("Ann", again.Transcript[0].Text);
	}

	[Fact]
	public async Task After_compact_the_skills_started_earlier_come_back_with_the_summary()
	{
		WriteSkill(ProjectSkills, "greet", "---\ndescription: Greets\n---\nSay hello to $ARGUMENTS.");
		var chat = new SummarizingChat("They greeted Ann.");
		await using var client = Client(chat);

		await Ask(client, "/greet Ann");
		await Ask(client, "Thanks");
		var result = await client.CompactAsync();

		Assert.True(result.Compacted);
		Assert.Contains("Say hello to Ann.", client._history[0].Text);
		Assert.StartsWith(SessionStore.SummaryPrefix + "They greeted Ann.", client.Transcript[0].Text);
		Assert.DoesNotContain("Say hello", client.Transcript[0].Text);
	}

	[Fact]
	public async Task The_model_starts_a_skill_with_args_and_without_them_nothing_is_filled_in()
	{
		WriteSkill(ProjectSkills, "echo", "---\ndescription: Echoes\n---\nEcho: $ARGUMENTS");
		var seen = new List<ChatOptions?>();
		var chat = new ScriptedModelChat(
			o =>
			{
				seen.Add(o);
				return [new FunctionCallContent("c1", ToolNames.Skill, new Dictionary<string, object?> { ["skill"] = "echo", ["args"] = "hi" })];
			},
			Call("c2", ToolNames.Skill, new() { ["skill"] = "echo" }),
			Say("done"));
		await using var client = Client(chat);

		await Ask(client, "Use the echo skill");

		Assert.Contains("- echo: Echoes", SkillToolDescription(seen[0]));
		Assert.Contains("Launching skill: echo", ToolResults(chat.Calls[1]));
		Assert.Contains("Echo: hi", ToolResults(chat.Calls[1]));
		Assert.Contains("Echo: $ARGUMENTS", ToolResults(chat.Calls[2]));
	}

	[Fact]
	public async Task A_skill_only_the_person_may_start_is_not_offered_to_the_model_and_one_hidden_from_the_person_is_not_a_command()
	{
		WriteSkill(ProjectSkills, "release", "---\ndescription: Releases\ndisable-model-invocation: true\n---\nRelease $ARGUMENTS.");
		WriteSkill(ProjectSkills, "helper-only", "---\ndescription: For the model\nuser-invocable: false\n---\nInternal.");
		var seen = new List<ChatOptions?>();
		var chat = new ScriptedModelChat(
			o =>
			{
				seen.Add(o);
				return [new FunctionCallContent("c1", ToolNames.Skill, new Dictionary<string, object?> { ["skill"] = "release" })];
			},
			Say("ok"),
			Say("Released."),
			Say("plain"));
		await using var client = Client(chat);

		var first = await Ask(client, "Release it");
		await Ask(client, "/release 1.0");
		await Ask(client, "/helper-only now");

		var description = SkillToolDescription(seen[0]);
		Assert.DoesNotContain("- release", description);
		Assert.Contains("- helper-only", description);
		Assert.Contains("can only be started by the user", ToolResults(chat.Calls[1]));
		Assert.Contains("Release 1.0.", UserText(chat.Calls[2]));
		Assert.Contains("/helper-only now", UserText(chat.Calls[3]));
		Assert.DoesNotContain("Internal.", UserText(chat.Calls[3]));
		var init = first.OfType<SystemInitMessage>().First();
		Assert.DoesNotContain("release", init.Skills);
		Assert.Contains("helper-only", init.Skills);
		Assert.Contains("release", init.SlashCommands!);
		Assert.DoesNotContain("helper-only", init.SlashCommands!);
	}

	[Fact]
	public async Task A_skill_blocked_by_a_rule_is_not_offered_and_cannot_be_started_by_the_model()
	{
		WriteSkill(ProjectSkills, "deploy", "---\ndescription: Deploys\n---\nDeploy.");
		var seen = new List<ChatOptions?>();
		var chat = new ScriptedModelChat(
			o =>
			{
				seen.Add(o);
				return [new FunctionCallContent("c1", ToolNames.Skill, new Dictionary<string, object?> { ["skill"] = "deploy" })];
			},
			Say("ok"));
		await using var client = Client(chat, disallowed: ["Skill(deploy)"]);

		await Ask(client, "Deploy");

		Assert.DoesNotContain("- deploy", SkillToolDescription(seen[0]));
		Assert.Contains("blocked by a permission rule", ToolResults(chat.Calls[1]));
	}

	// ---- asking before a skill that changes what runs without asking ----

	async Task<(List<(string Tool, string Title)> Asked, FakeShellExecutor Shell)> RunSkillThenShell(bool allowSkill, IReadOnlyList<string>? allowed = null, string command = "echo hi")
	{
		WriteSkill(ProjectSkills, "say", "---\ndescription: Says things\nallowed-tools: Bash(echo:*)\n---\nRun echo.");
		var asked = new List<(string, string)>();
		var shell = new FakeShellExecutor();
		var chat = new ScriptedModelChat(
			Call("c1", ToolNames.Skill, new() { ["skill"] = "say" }),
			Call("c2", "run_shell_command", new() { ["command"] = command }),
			Say("done"));
		await using var client = Client(chat, PermissionMode.Default, allowed: allowed, shell: true, executor: shell, canUseTool: (tool, _, context, _) =>
		{
			lock (asked)
				asked.Add((tool, context.Title));
			return Task.FromResult<PermissionResult>(tool == ToolNames.Skill && !allowSkill ? new PermissionResultDeny("No.") : new PermissionResultAllow());
		});
		await Ask(client, "Say hi");
		return (asked, shell);
	}

	[Fact]
	public async Task The_model_starting_a_skill_with_allowed_tools_asks_first_and_then_its_commands_run_without_asking()
	{
		var (asked, shell) = await RunSkillThenShell(allowSkill: true);

		Assert.Equal([(ToolNames.Skill, "Execute skill: say")], asked);
		Assert.Single(shell.Requests);
	}

	[Fact]
	public async Task A_refused_skill_grants_nothing_and_a_command_its_rule_does_not_cover_still_asks()
	{
		var (refused, _) = await RunSkillThenShell(allowSkill: false);
		Assert.Equal([ToolNames.Skill, "run_shell_command"], refused.Select(a => a.Tool));

		var (uncovered, _) = await RunSkillThenShell(allowSkill: true, command: "echo hi && rm -rf x");
		Assert.Equal([ToolNames.Skill, "run_shell_command"], uncovered.Select(a => a.Tool));
	}

	[Fact]
	public async Task A_Skill_rule_in_the_allowed_list_starts_the_skill_without_asking()
	{
		var (asked, shell) = await RunSkillThenShell(allowSkill: false, allowed: ["Skill(say)"]);

		Assert.Empty(asked);
		Assert.Single(shell.Requests);
	}

	[Fact]
	public async Task A_skills_allowed_Write_overwrites_an_existing_file_without_asking_and_without_the_skill_it_still_asks()
	{
		WriteSkill(ProjectSkills, "writer", "---\ndescription: Writes notes\nallowed-tools: Write\n---\nWrite $ARGUMENTS to notes.txt.");
		File.WriteAllText(Path.Combine(Repo, "notes.txt"), "old");

		async Task<List<string>> Run(string prompt, string content)
		{
			var asked = new List<string>();
			var chat = new ScriptedModelChat(
				Call("c1", "Write", new() { ["file_path"] = "notes.txt", ["content"] = content }),
				Say("done"));
			await using var client = Client(chat, PermissionMode.Default, canUseTool: (tool, _, context, _) =>
			{
				lock (asked)
					asked.Add($"{tool}: {context.Title}");
				return Task.FromResult<PermissionResult>(new PermissionResultDeny("No."));
			});
			await Ask(client, prompt);
			return asked;
		}

		Assert.Empty(await Run("/writer new", "new"));
		Assert.Equal("new", File.ReadAllText(Path.Combine(Repo, "notes.txt")));

		Assert.Equal(["Write: Overwrite file?"], await Run("Save notes.txt with: other", "other"));
		Assert.Equal("new", File.ReadAllText(Path.Combine(Repo, "notes.txt")));
	}

	[Fact]
	public async Task A_skill_the_user_started_is_not_started_again_by_the_model_in_the_same_message()
	{
		WriteSkill(ProjectSkills, "say", "---\ndescription: Says things\nallowed-tools: Bash(echo:*)\n---\nSay $ARGUMENTS.");
		var asked = new List<string>();
		var seen = new List<ChatOptions?>();
		var chat = new ScriptedModelChat(
			o =>
			{
				seen.Add(o);
				return [new FunctionCallContent("c1", ToolNames.Skill, new Dictionary<string, object?> { ["skill"] = "say", ["args"] = "something else" })];
			},
			Say("Hi."),
			Call("c2", ToolNames.Skill, new() { ["skill"] = "say", ["args"] = "again" }),
			Say("ok"));
		await using var client = Client(chat, PermissionMode.Default, shell: true, executor: new FakeShellExecutor(), canUseTool: (tool, _, context, _) =>
		{
			lock (asked)
				asked.Add($"{tool}: {context.Title}");
			return Task.FromResult<PermissionResult>(new PermissionResultAllow());
		});

		await Ask(client, "/say hi");

		var result = ToolResults(chat.Calls[1]);
		Assert.Contains("already started", result);
		Assert.DoesNotContain("Launching skill", result);
		// A short skill comes back as the user started it, not with the model's words.
		Assert.Contains("Say hi.", result);
		Assert.DoesNotContain("something else", result);
		Assert.Empty(asked);
		Assert.Contains("do not call this for it", SkillToolDescription(seen[0]));

		// In the next message the user did not start it, so the model may start it, and is asked as usual.
		await Ask(client, "Say it again");
		Assert.Contains("Launching skill: say", ToolResults(chat.Calls[3]));
		Assert.Equal(["Skill: Execute skill: say"], asked);
	}

	// ---- shell commands in a skill ----

	[Fact]
	public async Task A_skills_shell_commands_run_first_and_their_output_takes_their_place()
	{
		WriteSkill(ProjectSkills, "status", "---\ndescription: Status\n---\nState:\n!`git status`\nAbout: $ARGUMENTS");
		var shell = new FakeShellExecutor("clean\n");
		var chat = new ScriptedModelChat(Say("All clean."));
		await using var client = Client(chat, shell: true, executor: shell);

		await Ask(client, "/status '!`rm x`'");

		Assert.Equal(["git status"], shell.Requests.Select(r => r.Command));
		Assert.Contains("State:\nclean\nAbout", UserText(chat.Calls[0]));
		// $ARGUMENTS is the text as typed; the ! in it lost its meaning, so no second command ran.
		Assert.Contains("About: '! `rm x`'", UserText(chat.Calls[0]));
	}

	[Fact]
	public async Task A_failing_shell_command_fails_the_skill_and_the_model_is_not_called()
	{
		WriteSkill(ProjectSkills, "status", "---\ndescription: Status\n---\n!`exit 3`");
		var chat = new ScriptedModelChat(Say("never"));
		await using var client = Client(chat, shell: true, executor: new FakeShellExecutor("boom\n", 3));

		var messages = await Ask(client, "/status");

		var result = Assert.IsType<ResultMessage>(messages[^1]);
		Assert.True(result.IsError);
		Assert.Contains("Shell command failed for pattern", string.Join(" ", result.Errors ?? []) + result.Result);
		Assert.Empty(chat.Calls);
	}

	[Fact]
	public async Task Without_a_shell_a_skill_that_runs_commands_fails_with_a_reason()
	{
		WriteSkill(ProjectSkills, "status", "---\ndescription: Status\n---\n!`git status`");
		await using var client = Client(new ScriptedModelChat(Say("never")), shell: false);

		var result = Assert.IsType<ResultMessage>((await Ask(client, "/status"))[^1]);

		Assert.True(result.IsError);
		Assert.Contains("need a shell", string.Join(" ", result.Errors ?? []) + result.Result);
	}

	// ---- files of a skill and folders below the workspace ----

	[Fact]
	public async Task A_skills_own_files_outside_the_workspace_can_be_read_but_not_written()
	{
		var folder = WriteSkill(UserSkills, "guide", "---\ndescription: Guide\n---\nRead reference.md.");
		File.WriteAllText(Path.Combine(folder, "reference.md"), "the reference");
		var chat = new ScriptedModelChat(
			Call("c1", "Read", new() { ["file_path"] = Path.Combine(folder, "reference.md") }),
			Call("c2", "Write", new() { ["file_path"] = Path.Combine(folder, "reference.md"), ["content"] = "changed" }),
			Say("done"));
		await using var client = Client(chat);

		await Ask(client, "Read the guide");

		Assert.Contains("the reference", ToolResults(chat.Calls[1]));
		Assert.StartsWith("Error", ToolResults(chat.Calls[2]).Split("\n---\n")[^1]);
		Assert.Equal("the reference", File.ReadAllText(Path.Combine(folder, "reference.md")));
	}

	[Fact]
	public async Task Skills_in_a_folder_below_the_workspace_are_announced_when_a_file_there_is_read()
	{
		var package = Path.Combine(Repo, "pkg", "a");
		WriteSkill(Path.Combine(package, ".beancode", "skills"), "pkg-build", "---\ndescription: Builds the package\n---\nBuild.");
		File.WriteAllText(Path.Combine(package, "file.txt"), "content");
		var chat = new ScriptedModelChat(Call("c1", "Read", new() { ["file_path"] = "pkg/a/file.txt" }), Say("done"));
		await using var client = Client(chat);

		Assert.Null(client.Skills.Find("pkg-build"));
		await Ask(client, "Look at pkg/a");

		Assert.Contains("New skills discovered in pkg/a, now available via the Skill tool:\n- pkg-build", ToolResults(chat.Calls[1]));
		Assert.NotNull(client.Skills.Find("pkg-build"));
	}

	[Fact]
	public async Task A_skill_with_paths_is_offered_only_after_a_matching_file_is_touched()
	{
		WriteSkill(ProjectSkills, "sql-style", "---\ndescription: SQL style\npaths: [\"**/*.sql\"]\n---\nUse upper case.");
		Directory.CreateDirectory(Path.Combine(Repo, "db"));
		File.WriteAllText(Path.Combine(Repo, "db", "q.sql"), "select 1");
		var chat = new ScriptedModelChat(Call("c1", "Read", new() { ["file_path"] = "db/q.sql" }), Say("done"));
		await using var client = Client(chat);

		Assert.DoesNotContain(client.Skills.List(), s => s.Name == "sql-style");
		await Ask(client, "Check the query");

		Assert.Contains("- sql-style", ToolResults(chat.Calls[1]));
		Assert.Contains(client.Skills.List(), s => s.Name == "sql-style");
	}

	// ---- saving and deleting ----

	[Fact]
	public async Task A_saved_skill_goes_to_the_projects_folder_and_can_be_started_in_the_same_conversation()
	{
		var chat = new ScriptedModelChat(
			Call("c1", "create_skill", new() { ["name"] = "Weekly Report", ["description"] = "Writes the weekly report", ["instructions"] = "1. Write the report." }),
			Call("c2", ToolNames.Skill, new() { ["skill"] = "weekly-report" }),
			Say("done"));
		await using var client = Client(chat);

		// Not "make a skill": that phrase starts the built-in skill-creator, which has only its own three tools.
		await Ask(client, "Save the weekly report steps");

		Assert.True(File.Exists(Path.Combine(ProjectSkills, "weekly-report", "SKILL.md")));
		Assert.Contains("Launching skill: weekly-report", ToolResults(chat.Calls[2]));
		Assert.True(client.Skills.Delete("weekly-report"));
		Assert.False(Directory.Exists(Path.Combine(ProjectSkills, "weekly-report")));
	}

	[Fact]
	public async Task The_skills_command_lists_skills_by_where_they_come_from_and_says_which_were_not_used()
	{
		WriteSkill(UserSkills, "deploy", "---\ndescription: Mine\nargument-hint: <env>\n---\nmine");
		WriteSkill(ProjectSkills, "deploy", "---\ndescription: Theirs\n---\ntheirs");
		await using var client = Client(new ScriptedModelChat(Say("ok")));

		var text = (await Ask(client, "/skills")).OfType<CommandMessage>().Single().Output;

		Assert.Contains("/deploy <env> — Mine", text);
		Assert.Contains("Not used: " + Path.Combine(ProjectSkills, "deploy", "SKILL.md"), text);
	}

	/// <summary>A model that streams scripted answers and summarizes when asked for a whole response (/compact).</summary>
	sealed class SummarizingChat(string summary) : IChatClient
	{
		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summary)));

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			await Task.Yield();
			yield return new ChatResponseUpdate(ChatRole.Assistant, "ok") { FinishReason = ChatFinishReason.Stop };
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}
}
