using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The first fix round made <see cref="AgentClient.CallToolAsync"/> (the <c>/tool</c> command) answer "no such tool" for a tool the host put in <see cref="AgentClientOptions.DisallowedTools"/>. This is
/// how far that reaches: every spelling of a tool's name, entries that are aliases or wildcards, entries that name other tools (which must not block), the shell, a client that is configured again,
/// the card that must never be asked about a tool that is not there, and a normal run where the command must go on working.
/// </summary>
public class ToolCommandDisallowedToolsTests : IDisposable
{
	const string WriteArguments = """{"file_path":"notes.txt","content":"changed"}""";
	const string EditArguments = """{"file_path":"notes.txt","old_string":"original","new_string":"changed"}""";

	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-toolcommand-test-" + Guid.NewGuid().ToString("N"));

	public ToolCommandDisallowedToolsTests()
	{
		Directory.CreateDirectory(Work);
		File.WriteAllText(Notes, "original");
	}

	public void Dispose() => Directory.Delete(_root, true);

	string Work => Path.Combine(_root, "w");

	string Notes => Path.Combine(Work, "notes.txt");

	/// <summary>The tools a read-only run disallows, built the way the Agent Swarm adapter builds them: the built-in tools that write files, and the shell.</summary>
	static IReadOnlyList<string> ReadOnlyList { get; } = [.. AgentClient.BuiltInTools.Where(tool => tool.WritesFiles).Select(tool => tool.Name), "run_shell_command"];

	AgentClientOptions Options(IReadOnlyList<string>? tools = null, IReadOnlyList<string>? disallowed = null, FakeShellExecutor? executor = null, PermissionMode mode = PermissionMode.BypassPermissions, CanUseToolCallback? canUseTool = null) => new()
	{
		ChatClient = new NoModelChat(),
		DataPath = _root,
		WorkspacePath = Work,
		PermissionMode = mode,
		Tools = tools,
		DisallowedTools = disallowed ?? [],
		ShellCommands = executor is not null,
		ShellExecutor = executor,
		CanUseTool = canUseTool,
	};

	AgentClient Client(IReadOnlyList<string>? tools = null, IReadOnlyList<string>? disallowed = null, FakeShellExecutor? executor = null, PermissionMode mode = PermissionMode.BypassPermissions, CanUseToolCallback? canUseTool = null) =>
		new(Options(tools, disallowed, executor, mode, canUseTool));

	static string ArgumentsOf(string name) => name.Trim().StartsWith("edit", StringComparison.OrdinalIgnoreCase) ? EditArguments : WriteArguments;

	// ---- a disallowed tool is not found, in any spelling ----

	[Theory]
	[InlineData("Write", "Write")]
	[InlineData("Write", "write")]
	[InlineData("Write", "WRITE")]
	[InlineData("Write", "write_file")]
	[InlineData("Write", "Write_File")]
	[InlineData("Write", " Write ")]
	[InlineData("Write", "\tWrite")]
	[InlineData("write_file", "Write")]
	[InlineData("write", "Write")]
	[InlineData("WRITE", "write_file")]
	[InlineData("W*", "Write")]
	[InlineData("w*", "Write")]
	[InlineData("Wri*", "write_file")]
	[InlineData("Write*", "Write")]
	[InlineData("*", "Write")]
	[InlineData("Edit", "Edit")]
	[InlineData("Edit", "edit_file")]
	[InlineData("edit_file", "EDIT")]
	[InlineData("E*", "Edit")]
	[InlineData("*", "Edit")]
	public async Task A_tool_the_host_disallowed_is_not_found_in_any_spelling_of_the_entry_or_of_the_name(string entry, string name)
	{
		await using var client = Client(disallowed: [entry]);

		Assert.Null(await client.CallToolAsync(name, ArgumentsOf(name)));

		Assert.Equal("original", await File.ReadAllTextAsync(Notes));
		Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(Work).Select(Path.GetFileName));
	}

	[Theory]
	[InlineData("run_shell_command", "run_shell_command")]
	[InlineData("run_shell_command", "RUN_SHELL_COMMAND")]
	[InlineData("run_shell_command", " run_shell_command ")]
	[InlineData("RUN_SHELL_COMMAND", "run_shell_command")]
	[InlineData("run_*", "run_shell_command")]
	[InlineData("run_shell_comm*", "run_shell_command")]
	[InlineData("*", "run_shell_command")]
	public async Task The_shell_the_host_disallowed_is_not_found_in_any_spelling_and_the_executor_is_never_called(string entry, string name)
	{
		var executor = new FakeShellExecutor();
		await using var client = Client(disallowed: [entry], executor: executor);

		Assert.Null(await client.CallToolAsync(name, """{"command":"echo hi"}"""));

		Assert.Empty(executor.Requests);
	}

	[Theory]
	[InlineData("merge_pdf")]
	[InlineData("split_pdf")]
	public async Task The_other_file_writing_tools_of_the_read_only_list_are_not_found_either(string name)
	{
		await using var client = Client(disallowed: ReadOnlyList);

		Assert.Null(await client.CallToolAsync(name, "{}"));
	}

	[Fact]
	public async Task Under_the_whole_read_only_list_every_name_of_every_tool_on_it_finds_nothing_and_nothing_is_changed()
	{
		var executor = new FakeShellExecutor();
		await using var client = Client(disallowed: ReadOnlyList, executor: executor);
		var names = ReadOnlyList.SelectMany(tool => new[] { tool, tool.ToUpperInvariant(), tool.ToLowerInvariant(), " " + tool + " " })
			.Concat(["write_file", "edit_file", "Write_File", "EDIT_FILE"]).Distinct().ToList();

		foreach (var name in names)
			Assert.Null(await client.CallToolAsync(name, ArgumentsOf(name)));

		Assert.Equal("original", await File.ReadAllTextAsync(Notes));
		Assert.Empty(executor.Requests);
		Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(Work).Select(Path.GetFileName));
	}

	// ---- entries that do not name the tool do not block it ----

	[Theory]
	[InlineData("mcp__*")]
	[InlineData("mcp__files")]
	[InlineData("mcp__files__write")]
	[InlineData("Edit")]
	[InlineData("edit_file")]
	[InlineData("Wri")]
	[InlineData("WriteX")]
	[InlineData("Writer*")]
	[InlineData("Read*")]
	[InlineData("run_shell_command")]
	public async Task An_entry_that_names_other_tools_leaves_Write_callable(string entry)
	{
		await using var client = Client(disallowed: [entry]);

		Assert.NotNull(await client.CallToolAsync("Write", WriteArguments));

		Assert.Equal("changed", await File.ReadAllTextAsync(Notes));
	}

	[Fact]
	public async Task A_name_that_is_not_a_built_in_tool_finds_nothing_whatever_the_list_holds()
	{
		foreach (var disallowed in new string[][] { [], ["mcp__*"], ["mcp__files"], ["*"] })
		{
			await using var client = Client(disallowed: disallowed);

			Assert.Null(await client.CallToolAsync("mcp__files__read", "{}"));
			Assert.Null(await client.CallToolAsync("mcp__files", "{}"));
			Assert.Null(await client.CallToolAsync("no_such_tool", "{}"));
		}
	}

	// ---- a normal run: the command goes on working ----

	[Theory]
	[InlineData("Write")]
	[InlineData("write")]
	[InlineData("WRITE")]
	[InlineData("write_file")]
	[InlineData(" Write ")]
	public async Task In_a_run_that_may_change_things_the_command_writes_a_file_in_every_spelling_of_Write(string name)
	{
		await using var client = Client();

		var text = await client.CallToolAsync(name, $$"""{"file_path":"notes.txt","content":"by {{name.Trim()}}"}""");

		Assert.NotNull(text);
		Assert.Equal("by " + name.Trim(), await File.ReadAllTextAsync(Notes));
	}

	[Theory]
	[InlineData("Edit")]
	[InlineData("edit_file")]
	[InlineData("EDIT")]
	public async Task In_a_run_that_may_change_things_the_command_edits_a_file_in_every_spelling_of_Edit(string name)
	{
		await using var client = Client();

		Assert.NotNull(await client.CallToolAsync(name, EditArguments));

		Assert.Equal("changed", await File.ReadAllTextAsync(Notes));
	}

	[Fact]
	public async Task In_a_run_that_may_change_things_the_command_runs_the_shell_once_through_the_executor()
	{
		var executor = new FakeShellExecutor("hi\n", 0);
		await using var client = Client(executor: executor);

		Assert.NotNull(await client.CallToolAsync("run_shell_command", """{"command":"echo hi"}"""));

		Assert.Equal("echo hi", Assert.Single(executor.Requests).Command);
	}

	[Fact]
	public async Task Under_the_read_only_list_Read_still_works_and_shows_the_file()
	{
		await using var client = Client(disallowed: ReadOnlyList, executor: new FakeShellExecutor());

		var text = await client.CallToolAsync("Read", """{"file_path":"notes.txt"}""");

		Assert.Contains("original", text);
		Assert.Contains("original", await client.CallToolAsync("read_file", """{"file_path":"notes.txt"}"""));
	}

	[Fact]
	public void The_read_only_list_names_Write_Edit_the_pdf_writers_and_the_shell_and_nothing_that_reads()
	{
		Assert.Contains("Write", ReadOnlyList);
		Assert.Contains("Edit", ReadOnlyList);
		Assert.Contains("run_shell_command", ReadOnlyList);
		Assert.DoesNotContain("Read", ReadOnlyList);
		Assert.DoesNotContain("Glob", ReadOnlyList);
		Assert.DoesNotContain("Grep", ReadOnlyList);
	}

	// ---- how the two lists work together ----

	[Fact]
	public async Task When_the_Tools_list_and_DisallowedTools_both_exist_the_disallowed_tool_is_not_found_and_a_tool_only_left_out_of_Tools_can_still_be_called()
	{
		await using var client = Client(tools: ["Read"], disallowed: ["Write"]);

		Assert.Null(await client.CallToolAsync("Write", WriteArguments));
		Assert.Equal("original", await File.ReadAllTextAsync(Notes));

		Assert.NotNull(await client.CallToolAsync("Edit", EditArguments));
		Assert.Equal("changed", await File.ReadAllTextAsync(Notes));
	}

	[Fact]
	public async Task A_client_that_is_configured_again_follows_the_new_list_in_both_directions()
	{
		await using var client = Client();
		Assert.NotNull(await client.CallToolAsync("Write", WriteArguments));
		Assert.Equal("changed", await File.ReadAllTextAsync(Notes));
		await File.WriteAllTextAsync(Notes, "original");

		client.Configure(Options(disallowed: ["Write"]));
		Assert.Null(await client.CallToolAsync("Write", WriteArguments));
		Assert.Equal("original", await File.ReadAllTextAsync(Notes));

		client.Configure(Options());
		Assert.NotNull(await client.CallToolAsync("Write", WriteArguments));
		Assert.Equal("changed", await File.ReadAllTextAsync(Notes));
	}

	// ---- the card ----

	[Fact]
	public async Task The_card_is_never_asked_about_a_tool_that_is_disallowed_and_is_asked_in_a_run_that_may_change_things()
	{
		var asked = new List<string>();
		CanUseToolCallback card = (tool, _, _, _) =>
		{
			asked.Add(tool);
			return Task.FromResult<PermissionResult>(new PermissionResultDeny("Not now."));
		};

		await using (var readOnly = Client(disallowed: ReadOnlyList, mode: PermissionMode.Default, canUseTool: card, executor: new FakeShellExecutor()))
		{
			Assert.Null(await readOnly.CallToolAsync("Write", WriteArguments));
			Assert.Null(await readOnly.CallToolAsync("run_shell_command", """{"command":"echo hi"}"""));
		}

		Assert.Empty(asked);

		await using (var normal = Client(mode: PermissionMode.Default, canUseTool: card))
		{
			await normal.CallToolAsync("Write", WriteArguments);
		}

		Assert.Equal(["Write"], asked);
		Assert.Equal("original", await File.ReadAllTextAsync(Notes));
	}
}
