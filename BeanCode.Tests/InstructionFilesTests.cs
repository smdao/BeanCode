using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// REQ-001 (.req/REQ-001-init-beancode-md-and-folder-trust.md), the loader: BEANCODE.md files found as Claude Code finds CLAUDE.md files (LOAD-1 to
/// LOAD-16), the way they are written into the prompt, the size warnings and the MEMORY.md limits.
/// </summary>
public class InstructionFilesTests : IDisposable
{
	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-instr-" + Guid.NewGuid().ToString("N"));
	readonly string _parent;
	readonly string _workspace;
	readonly string _user;

	public InstructionFilesTests()
	{
		_parent = Path.Combine(_root, "parent");
		_workspace = Path.Combine(_parent, "ws");
		_user = Path.Combine(_root, "user");
		Directory.CreateDirectory(_workspace);
		Directory.CreateDirectory(_user);
	}

	public void Dispose() => Directory.Delete(_root, true);

	void Write(string path, string text)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, text);
	}

	InstructionLoad Load(bool project = true, bool external = false, IReadOnlyList<string>? excludes = null) =>
		new InstructionLoader(new InstructionSettings { Workspace = _workspace, UserDirectory = _user, ProjectFiles = project, AllowExternalImports = external, Excludes = excludes ?? [] }).Load();

	IReadOnlyList<string> Names(InstructionLoad load) => [.. load.Files.Select(f => Path.GetRelativePath(_root, f.Path).Replace('\\', '/'))];

	[Fact]
	public void Every_folder_down_to_the_workspace_gives_its_four_kinds_of_file_after_the_users_own_far_folders_first()
	{
		Write(Path.Combine(_user, "BEANCODE.md"), "user");
		Write(Path.Combine(_user, "rules", "u.md"), "user rule");
		Write(Path.Combine(_parent, "BEANCODE.md"), "parent");
		Write(Path.Combine(_parent, "BEANCODE.local.md"), "parent local");
		Write(Path.Combine(_workspace, "BEANCODE.md"), "project");
		Write(Path.Combine(_workspace, ".beancode", "BEANCODE.md"), "project alt");
		Write(Path.Combine(_workspace, ".beancode", "rules", "b.md"), "rule b");
		Write(Path.Combine(_workspace, ".beancode", "rules", "a.md"), "rule a");
		Write(Path.Combine(_workspace, "BEANCODE.local.md"), "local");

		var load = Load();

		Assert.Equal(
			["user/BEANCODE.md", "user/rules/u.md", "parent/BEANCODE.md", "parent/BEANCODE.local.md", "parent/ws/BEANCODE.md", "parent/ws/.beancode/BEANCODE.md",
				"parent/ws/.beancode/rules/a.md", "parent/ws/.beancode/rules/b.md", "parent/ws/BEANCODE.local.md"],
			Names(load));
		Assert.Equal(InstructionKind.User, load.Files[0].Kind);
		Assert.Equal(InstructionKind.Local, load.Files[^1].Kind);
	}

	[Fact]
	public void The_root_of_the_drive_is_not_one_of_the_folders()
	{
		var folders = new InstructionLoader(new InstructionSettings { Workspace = _workspace, ProjectFiles = true }).FoldersDownToWorkspace().ToList();

		Assert.DoesNotContain(folders, f => Path.GetPathRoot(f) == f || f == "/");
		Assert.Equal(_workspace, folders[^1]);
	}

	[Fact]
	public void An_untrusted_folder_gives_only_the_users_own_files()
	{
		Write(Path.Combine(_user, "BEANCODE.md"), "user");
		Write(Path.Combine(_workspace, "BEANCODE.md"), "project");

		Assert.Equal(["user/BEANCODE.md"], Names(Load(project: false)));
	}

	[Fact]
	public void Imports_follow_relative_paths_at_most_five_files_deep_and_a_loop_ends()
	{
		Write(Path.Combine(_workspace, "BEANCODE.md"), "see @docs/a.md");
		Write(Path.Combine(_workspace, "docs", "a.md"), "A @b.md");
		Write(Path.Combine(_workspace, "docs", "b.md"), "B @c.md");
		Write(Path.Combine(_workspace, "docs", "c.md"), "C @d.md");
		Write(Path.Combine(_workspace, "docs", "d.md"), "D @e.md and back to @a.md");
		Write(Path.Combine(_workspace, "docs", "e.md"), "E");

		var load = Load();

		Assert.Equal(["parent/ws/BEANCODE.md", "parent/ws/docs/a.md", "parent/ws/docs/b.md", "parent/ws/docs/c.md", "parent/ws/docs/d.md"], Names(load));
		Assert.Equal(Path.Combine(_workspace, "BEANCODE.md"), load.Files[1].Parent);
	}

	[Fact]
	public void An_at_sign_in_code_in_a_comment_or_in_a_word_is_not_an_import()
	{
		Write(Path.Combine(_workspace, "BEANCODE.md"), "Mail me@x.md. `@span.md`\n```\n@block.md\n```\n<!-- @comment.md -->\nReal: @real.md");
		foreach (var name in new[] { "x.md", "span.md", "block.md", "comment.md", "real.md" })
			Write(Path.Combine(_workspace, name), name);

		Assert.Equal(["parent/ws/BEANCODE.md", "parent/ws/real.md"], Names(Load()));
	}

	[Fact]
	public void A_project_import_from_outside_the_workspace_waits_for_approval_but_the_users_own_import_does_not()
	{
		var outside = Path.Combine(_root, "shared.md");
		Write(outside, "shared");
		Write(Path.Combine(_workspace, "BEANCODE.md"), $"@{outside}");
		Write(Path.Combine(_user, "BEANCODE.md"), $"@{outside}");

		var blocked = Load();
		Assert.Equal([outside], blocked.BlockedExternalImports);
		// The user's file imported it first, so it is in once, as the user's.
		Assert.Contains("shared.md", Names(blocked));

		Write(Path.Combine(_user, "BEANCODE.md"), "no import");
		Assert.DoesNotContain("shared.md", Names(Load()));
		Assert.Contains("shared.md", Names(Load(external: true)));
	}

	[Fact]
	public void Excluded_files_are_not_read()
	{
		Write(Path.Combine(_workspace, "BEANCODE.md"), "project");
		Write(Path.Combine(_workspace, "BEANCODE.local.md"), "local");

		Assert.Equal(["parent/ws/BEANCODE.md"], Names(Load(excludes: ["**/BEANCODE.local.md"])));
	}

	[Fact]
	public void A_rule_with_paths_and_a_subfolders_file_arrive_once_when_a_matching_file_is_touched()
	{
		Write(Path.Combine(_workspace, ".beancode", "rules", "ts.md"), "---\npaths:\n  - \"src/**/*.ts\"\n---\nUse strict types.");
		Write(Path.Combine(_workspace, "sub", "BEANCODE.md"), "Sub rules.");
		var loader = new InstructionLoader(new InstructionSettings { Workspace = _workspace, ProjectFiles = true });
		var load = loader.Load();
		Assert.Empty(load.Files);
		var nested = new NestedInstructions(loader, load.Files, load.ConditionalRules);

		Assert.Null(nested.OnFileTouched(Path.Combine(_workspace, "readme.md")));
		var ts = nested.OnFileTouched(Path.Combine(_workspace, "src", "app", "x.ts"));
		Assert.Contains("Use strict types.", ts);
		Assert.Null(nested.OnFileTouched(Path.Combine(_workspace, "src", "y.ts")));
		var sub = nested.OnFileTouched(Path.Combine(_workspace, "sub", "file.cs"));
		Assert.Contains("Sub rules.", sub);
		Assert.Contains("Contents of " + Path.Combine(_workspace, "sub", "BEANCODE.md"), sub);
		Assert.Null(nested.OnFileTouched(Path.Combine(_workspace, "sub", "other.cs")));
		// A helper starts from the session's start, so it is told again.
		Assert.Contains("Sub rules.", nested.ForHelper().OnFileTouched(Path.Combine(_workspace, "sub", "other.cs")));
	}

	[Fact]
	public void The_prompt_block_uses_the_wording_of_Claude_Code()
	{
		var text = InstructionText.Render(
		[
			new InstructionFile("/u/BEANCODE.md", InstructionKind.User, "u"),
			new InstructionFile("/p/BEANCODE.md", InstructionKind.Project, "p"),
			new InstructionFile("/p/BEANCODE.local.md", InstructionKind.Local, "l"),
		])!;

		Assert.StartsWith("Codebase and user instructions are shown below. Be sure to adhere to these instructions. IMPORTANT: These instructions OVERRIDE any default behavior and you MUST follow them exactly as written.", text);
		Assert.Contains("Contents of /u/BEANCODE.md (user's private global instructions for all projects):\n\nu", text);
		Assert.Contains("Contents of /p/BEANCODE.md (project instructions, checked into the codebase):", text);
		Assert.Contains("Contents of /p/BEANCODE.local.md (user's private project instructions, not checked in):", text);
		Assert.Null(InstructionText.Render([]));
	}

	[Fact]
	public void Size_warnings_use_the_limits_of_Claude_Code_scaled_to_the_window()
	{
		Assert.Equal(40_000, InstructionText.FileLimit(4_096));
		Assert.Equal(175_000, InstructionText.FileLimit(1_000_000));
		Assert.Equal(120_000, InstructionText.TotalLimit(4_096));
		var big = new InstructionFile("/p/BEANCODE.md", InstructionKind.Project, new string('x', 40_001));
		var parts = Enumerable.Range(0, 4).Select(i => new InstructionFile($"/p/{i}.md", InstructionKind.Project, new string('y', 35_000))).ToList();

		var warnings = InstructionText.Warnings([big, .. parts], 4_096);

		Assert.Contains("Large /p/BEANCODE.md will impact performance (40,001 chars > 40,000)", warnings);
		Assert.Contains(warnings, w => w.StartsWith("Instruction files will impact performance: 4 files, 140,000 chars in total > 120,000", StringComparison.Ordinal));
	}

}

/// <summary>REQ-001 through the SDK: /init (INIT-*), the instruction block in the prompt, helpers (LOAD-12), file attachments (LOAD-16) and auto-memory (AUTO-*).</summary>
public class InstructionFilesClientTests : IDisposable
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-instr-client-" + Guid.NewGuid().ToString("N"));
	readonly string _workspace;

	public InstructionFilesClientTests()
	{
		_workspace = Path.Combine(_folder, "ws");
		Directory.CreateDirectory(_workspace);
	}

	public void Dispose() => Directory.Delete(_folder, true);

	/// <summary>A model that records the system prompt and tool names of each call, and answers with the scripted replies in turn.</summary>
	sealed class Recorder
	{
		public List<string?> Instructions { get; } = [];
		public List<IReadOnlyList<string>> Tools { get; } = [];
		public ScriptedModelChat Chat { get; }

		public Recorder(params Func<IList<AIContent>>[] replies)
		{
			var next = 0;
			Chat = new ScriptedModelChat(options =>
			{
				lock (Instructions)
				{
					Instructions.Add(options?.Instructions);
					Tools.Add([.. options?.Tools?.Select(t => t.Name) ?? []]);
				}
				return replies[Math.Min(next++, replies.Length - 1)]();
			});
		}
	}

	AgentClient Client(Recorder model, InstructionFilesOptions? files, Func<string, IReadOnlyList<string>?, CancellationToken, Task<string?>>? ask = null,
		AgentOptions? runtime = null, IReadOnlyDictionary<string, AgentDefinition>? agents = null, List<string>? asked = null) => new(new AgentClientOptions
	{
		ChatClient = model.Chat,
		DataPath = Path.Combine(_folder, "data"),
		WorkspacePath = _workspace,
		SessionStore = SessionStore.ForProject(_workspace, Path.Combine(_folder, "sessions")),
		InstructionFiles = files,
		OnAskUser = ask,
		Runtime = runtime ?? new AgentOptions { ContextTokens = 32_000, RouteToolsByRequest = false },
		Agents = agents,
		CanUseTool = (name, _, _, _) =>
		{
			lock (asked ?? [])
				asked?.Add(name);
			return Task.FromResult<PermissionResult>(new PermissionResultAllow());
		},
	});

	static async Task<List<AgentMessage>> Run(AgentClient client, string prompt)
	{
		var messages = new List<AgentMessage>();
		await foreach (var m in client.QueryAsync(prompt))
			messages.Add(m);
		return messages;
	}

	static IList<AIContent> Text(string t) => [new TextContent(t)];

	static IList<AIContent> Call(string id, string name, Dictionary<string, object?> args) => [new FunctionCallContent(id, name, args)];

	InstructionFilesOptions Files() => new() { ProjectFiles = true, UserDirectory = Path.Combine(_folder, "user") };

	[Fact]
	public async Task Init_sends_the_interactive_prompt_when_someone_can_answer_and_ignores_the_text_after_it()
	{
		var model = new Recorder(() => Text("Done."));
		await using var client = Client(model, null, ask: (_, _, _) => Task.FromResult<string?>("ok"));

		var messages = await Run(client, "/init please focus on tests");

		var sent = Assert.Single(model.Chat.Calls).Last(m => m.Role == ChatRole.User).Text;
		Assert.StartsWith("You are setting up BEANCODE.md for this repository", sent);
		Assert.Contains("## Stage 8: Summary", sent);
		Assert.Contains("# BEANCODE.md\n\nThis file provides guidance to BeanCode when working with code in this repository.", sent);
		Assert.DoesNotContain("please focus on tests", sent);
		Assert.DoesNotContain("{{", sent);
		Assert.DoesNotContain("/plugin", sent);
		Assert.Equal(InitCommand.Output, Assert.Single(messages.OfType<CommandMessage>()).Output);
		Assert.Contains(client.Commands, c => c.Name == "init" && c.Description == "Initialize new BEANCODE.md file(s) and optional skills with codebase documentation");
	}

	[Fact]
	public async Task Init_decides_alone_when_nobody_can_answer()
	{
		var model = new Recorder(() => Text("Done."));
		await using var client = Client(model, null);

		await Run(client, "/init");

		var sent = Assert.Single(model.Chat.Calls).Last(m => m.Role == ChatRole.User).Text;
		Assert.StartsWith("You are setting up BEANCODE.md for this repository. Nobody can answer questions in this run", sent);
		Assert.Contains("Include:\n- build, test and lint commands", sent);
		Assert.Contains("complete content you would have written", sent);
		Assert.DoesNotContain("{{", sent);
	}

	[Fact]
	public async Task The_instruction_files_come_after_the_hosts_text_and_a_new_conversation_reads_them_again()
	{
		File.WriteAllText(Path.Combine(_workspace, "BEANCODE.md"), "Use tabs.");
		var model = new Recorder(() => Text("ok"));
		await using var client = Client(model, Files());

		await Run(client, "hi");
		Assert.Contains($"Contents of {Path.Combine(_workspace, "BEANCODE.md")} (project instructions, checked into the codebase):\n\nUse tabs.", model.Instructions[0]);
		Assert.Single(client.InstructionFiles);

		File.WriteAllText(Path.Combine(_workspace, "BEANCODE.md"), "Use spaces.");
		client.Reset();
		await Run(client, "hi");
		Assert.Contains("Use spaces.", model.Instructions[1]);
	}

	[Fact]
	public async Task Reading_a_file_in_a_subfolder_attaches_its_BEANCODE_md_to_the_result_once()
	{
		Directory.CreateDirectory(Path.Combine(_workspace, "sub"));
		File.WriteAllText(Path.Combine(_workspace, "sub", "BEANCODE.md"), "Sub folder rule.");
		File.WriteAllText(Path.Combine(_workspace, "sub", "a.txt"), "a");
		File.WriteAllText(Path.Combine(_workspace, "sub", "b.txt"), "b");
		var model = new Recorder(
			() => Call("r1", "Read", new() { ["file_path"] = "sub/a.txt" }),
			() => Call("r2", "Read", new() { ["file_path"] = "sub/b.txt" }),
			() => Text("done"));
		await using var client = Client(model, Files());

		await Run(client, "read them");

		var results = model.Chat.Calls[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? "").ToList();
		Assert.Equal(2, results.Count);
		Assert.Contains("Sub folder rule.", results[0]);
		Assert.DoesNotContain("Sub folder rule.", results[1]);
		Assert.DoesNotContain("Sub folder rule.", model.Instructions[0]);
	}

	[Fact]
	public async Task A_helper_gets_the_instruction_files_unless_its_definition_leaves_them_out()
	{
		File.WriteAllText(Path.Combine(_workspace, "BEANCODE.md"), "Project rule X.");
		var agents = new Dictionary<string, AgentDefinition>
		{
			["with"] = new("A helper", "Do it."),
			["without"] = new("A helper", "Do it.", OmitBeancodeMd: true),
		};
		foreach (var (type, expected) in new[] { ("with", true), ("without", false) })
		{
			var model = new Recorder(
				() => Call("a1", "Agent", new() { ["prompt"] = "look", ["subagent_type"] = type, ["description"] = "look" }),
				() => Text("helper answer"),
				() => Text("done"));
			await using var client = Client(model, Files(), agents: agents);

			await Run(client, "use a helper");

			Assert.Contains("Project rule X.", model.Instructions[0]);
			Assert.Equal(expected, model.Instructions[1]?.Contains("Project rule X.") == true);
		}
	}

	[Fact]
	public async Task Auto_memory_notes_are_kept_in_the_memory_folder_and_reach_the_next_session_and_its_helpers()
	{
		var notes = Path.Combine(_folder, "notes");
		AgentClient Make(Recorder model, IReadOnlyDictionary<string, AgentDefinition>? agents = null) => new(new AgentClientOptions
		{
			ChatClient = model.Chat,
			DataPath = Path.Combine(_folder, "data-" + Guid.NewGuid().ToString("N")),
			WorkspacePath = _workspace,
			MemoryFolder = notes,
			InstructionFiles = Files(),
			Agents = agents,
			Runtime = new AgentOptions { ContextTokens = 32_000, RouteToolsByRequest = false },
			CanUseTool = (_, _, _, _) => Task.FromResult<PermissionResult>(new PermissionResultAllow()),
		});
		var first = new Recorder(() => Call("m1", "remember", new() { ["note"] = "The user prefers tabs for indentation" }), () => Text("Saved."));
		await using (var client = Make(first))
			await Run(client, "Remember that I prefer tabs.");
		Assert.True(File.Exists(Path.Combine(notes, "memory.db")));

		// A new client with a new data folder: the notes come from the memory folder.
		var second = new Recorder(
			() => Call("a1", "Agent", new() { ["prompt"] = "look", ["subagent_type"] = "helper", ["description"] = "look" }),
			() => Text("helper answer"),
			() => Text("done"));
		await using var again = Make(second, new Dictionary<string, AgentDefinition> { ["helper"] = new("A helper", "Do it.") });
		await Run(again, "use a helper");

		Assert.Contains("prefers tabs", second.Instructions[0]);
		Assert.Contains("prefers tabs", second.Instructions[1]);
	}

	/// <summary>A small Python project like the one on the Desktop: README, Makefile, pyproject.toml and Copilot rules.</summary>
	void SampleProject()
	{
		File.WriteAllText(Path.Combine(_workspace, "README.md"), "# todo-cli\n\nA tiny command line to keep a to-do list.\n");
		File.WriteAllText(Path.Combine(_workspace, "Makefile"), ".PHONY: test\ntest:\n\tpytest -q\nlint:\n\truff check src tests\n");
		File.WriteAllText(Path.Combine(_workspace, "pyproject.toml"), "[project]\nname = \"todo\"\nrequires-python = \">=3.11\"\n[project.optional-dependencies]\ndev = [\"pytest>=8\", \"ruff\"]\n[tool.ruff]\nline-length = 100\n");
		Directory.CreateDirectory(Path.Combine(_workspace, ".github"));
		File.WriteAllText(Path.Combine(_workspace, ".github", "copilot-instructions.md"), "- Tests must set TODO_FILE to a temp path.\n");
		Directory.CreateDirectory(Path.Combine(_workspace, "src"));
		Directory.CreateDirectory(Path.Combine(_workspace, "node_modules"));
	}

	[Fact]
	public void The_facts_hold_the_commands_the_readme_and_the_rules_within_the_limit()
	{
		SampleProject();

		var facts = InitFacts.Gather(_workspace);

		Assert.Contains("test: pytest -q", facts);
		Assert.Contains("lint: ruff check src tests", facts);
		Assert.DoesNotContain(".PHONY", facts);
		Assert.Contains("requires-python = \">=3.11\"", facts);
		Assert.Contains("line-length = 100", facts);
		Assert.Contains("A tiny command line", facts);
		Assert.Contains("TODO_FILE", facts);
		Assert.Contains("src/", facts);
		Assert.DoesNotContain("node_modules", facts);
		Assert.True(facts.Length <= InitFacts.MaxChars);
		Assert.True(InitFacts.Gather(_workspace, 300).Length <= 302);
	}

	[Fact]
	public void Lines_that_say_nothing_was_found_and_empty_sections_are_dropped()
	{
		// The answer Apple Intelligence gave for the sample project.
		var apple = "## Commands\nbuild: no commands found\ntest: pytest -q\nlint: ruff check src tests\nrun: no commands found\n\n## Conventions\n\n## Gotchas\nTests must set TODO_FILE to a temp path.";

		Assert.Equal("## Commands\ntest: pytest -q\nlint: ruff check src tests\n\n## Gotchas\nTests must set TODO_FILE to a temp path.", InitCompactCommand.DropEmpty(apple));
	}

	[Fact]
	public void The_answer_is_cleaned_and_always_starts_with_the_two_lines()
	{
		var cleaned = InitCompactCommand.Clean("```markdown\n# BEANCODE.md\n\n\n\n## Commands\n- Test: make test\n```");

		Assert.Equal(InitCompactCommand.Header + "\n\n## Commands\n- Test: make test", cleaned);
		Assert.Equal("", InitCompactCommand.Clean("  "));
	}

	[Fact]
	public async Task Init_on_a_small_window_says_so_and_runs_init_compact_with_one_call_and_no_tools()
	{
		SampleProject();
		var model = new Recorder(() => Text("## Commands\n- Test: `make test`"));
		await using var client = Client(model, null, ask: (_, _, _) => Task.FromResult<string?>("Yes"), runtime: new AgentOptions { ContextTokens = 4_096 });

		var messages = await Run(client, "/init");

		var sent = Assert.Single(model.Chat.Calls).Last(m => m.Role == ChatRole.User).Text;
		Assert.StartsWith("Write the BEANCODE.md file for this repository from the facts below.", sent);
		Assert.Contains("test: pytest -q", sent);
		Assert.Empty(model.Tools[0]);
		var output = Assert.Single(messages.OfType<CommandMessage>()).Output;
		Assert.StartsWith(InitCompactCommand.FallbackNotice, output);
		Assert.Contains("Wrote BEANCODE.md", output);
		Assert.Equal(InitCompactCommand.Header + "\n\n## Commands\n- Test: `make test`\n", File.ReadAllText(Path.Combine(_workspace, "BEANCODE.md")));
	}

	[Fact]
	public async Task Init_compact_writes_only_after_yes_or_when_write_is_allowed()
	{
		SampleProject();
		var target = Path.Combine(_workspace, "BEANCODE.md");
		string? asked = null;

		var no = new Recorder(() => Text("## Commands\n- Test: make test"));
		await using (var client = Client(no, null, ask: (q, _, _) => { asked = q; return Task.FromResult<string?>("No"); }))
			Assert.Contains("was not written", Assert.Single((await Run(client, "/init-compact")).OfType<CommandMessage>()).Output);
		Assert.False(File.Exists(target));
		Assert.StartsWith("Write BEANCODE.md?", asked);
		Assert.Contains("- Test: make test", asked);

		// Nobody to ask and Write not allowed: the content is shown, nothing is written.
		var alone = new Recorder(() => Text("## Commands\n- Test: make test"));
		await using (var client = Client(alone, null))
			Assert.Contains("- Test: make test", Assert.Single((await Run(client, "/init-compact")).OfType<CommandMessage>()).Output);
		Assert.False(File.Exists(target));

		// Nobody to ask, Write allowed: written.
		var allowed = new Recorder(() => Text("## Commands\n- Test: make test"));
		await using (var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = allowed.Chat, DataPath = Path.Combine(_folder, "data2"), WorkspacePath = _workspace, AllowedTools = ["Write"],
			Runtime = new AgentOptions { ContextTokens = 4_096 },
		}))
			await Run(client, "/init-compact");
		Assert.Contains("- Test: make test", File.ReadAllText(target));

		// A file that exists is sent to the model, and the question says it is replaced.
		var again = new Recorder(() => Text("## Commands\n- Test: make test T=name"));
		await using (var client = Client(again, null, ask: (q, _, _) => { asked = q; return Task.FromResult<string?>("Yes"); }))
			Assert.Contains("Updated BEANCODE.md", Assert.Single((await Run(client, "/init-compact")).OfType<CommandMessage>()).Output);
		Assert.Contains("The repository already has this BEANCODE.md", again.Chat.Calls[0].Last(m => m.Role == ChatRole.User).Text);
		Assert.Contains("replaces the current file", asked);
		Assert.Contains("T=name", File.ReadAllText(target));
	}
}
