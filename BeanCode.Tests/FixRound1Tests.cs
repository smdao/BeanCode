using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// Three behaviours a host relies on that the review of spec 086 found missing: a tool the host disallowed cannot be reached by a direct call either, a connectors file with a value of the wrong kind lists
/// the entries that are right, and a session file that cannot be read is left out of the list.
/// </summary>
public class FixRound1Tests : IDisposable
{
	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-fix1-test-" + Guid.NewGuid().ToString("N"));

	public FixRound1Tests() => Directory.CreateDirectory(Path.Combine(_root, "w"));

	public void Dispose()
	{
		foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
			if (!OperatingSystem.IsWindows())
				File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
		Directory.Delete(_root, true);
	}

	string Work => Path.Combine(_root, "w");

	AgentClient Client(IReadOnlyList<string>? tools = null, IReadOnlyList<string>? disallowed = null, FakeShellExecutor? executor = null) => new(new AgentClientOptions
	{
		ChatClient = new NoModelChat(),
		DataPath = _root,
		WorkspacePath = Work,
		PermissionMode = PermissionMode.BypassPermissions,
		Tools = tools,
		DisallowedTools = disallowed ?? [],
		ShellCommands = executor is not null,
		ShellExecutor = executor,
	});

	// ---- a direct tool call ----

	[Theory]
	[InlineData("Write", """{"file_path":"notes.txt","content":"changed"}""")]
	[InlineData("write", """{"file_path":"notes.txt","content":"changed"}""")]
	[InlineData("Edit", """{"file_path":"notes.txt","old_string":"original","new_string":"changed"}""")]
	public async Task A_tool_the_host_disallowed_is_not_found_by_a_direct_call_and_changes_nothing(string tool, string arguments)
	{
		await File.WriteAllTextAsync(Path.Combine(Work, "notes.txt"), "original");
		await using var client = Client(disallowed: ["Write", "Edit"]);

		Assert.Null(await client.CallToolAsync(tool, arguments));

		Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(Work, "notes.txt")));
	}

	[Fact]
	public async Task The_shell_the_host_disallowed_is_not_found_by_a_direct_call_and_the_executor_is_not_called()
	{
		var executor = new FakeShellExecutor("hi\n", 0);
		await using var client = Client(disallowed: ["run_shell_command"], executor: executor);

		Assert.Null(await client.CallToolAsync("run_shell_command", """{"command":"echo hi"}"""));

		Assert.Empty(executor.Requests);
	}

	[Fact]
	public async Task A_tool_the_Tools_list_leaves_out_can_still_be_called_directly_as_the_command_promises()
	{
		await using var client = Client(tools: ["Read"]);

		var text = await client.CallToolAsync("Write", """{"file_path":"made.txt","content":"by hand"}""");

		Assert.NotNull(text);
		Assert.Equal("by hand", await File.ReadAllTextAsync(Path.Combine(Work, "made.txt")));
	}

	[Theory]
	[InlineData("src/App.jsx")]
	[InlineData("src/main.tsx")]
	[InlineData("Dockerfile")]
	[InlineData(".gitignore")]
	[InlineData("cmd/main.go")]
	public async Task Write_saves_any_text_file_as_Claude_Codes_does(string path)
	{
		await using var client = Client(tools: ["Read"]);

		await client.CallToolAsync("Write", $$"""{"file_path":"{{path}}","content":"text"}""");

		Assert.Equal("text", await File.ReadAllTextAsync(Path.Combine(Work, path)));
	}

	[Fact]
	public async Task Write_refuses_a_binary_file_type()
	{
		await using var client = Client(tools: ["Read"]);

		var text = await client.CallToolAsync("Write", """{"file_path":"logo.png","content":"not an image"}""");

		Assert.Contains("binary file type", text);
		Assert.False(File.Exists(Path.Combine(Work, "logo.png")));
	}

	// ---- the connectors file ----

	string McpFile(string servers)
	{
		var path = Path.Combine(_root, "mcp.json");
		File.WriteAllText(path, $$"""{ "mcpServers": { {{servers}} } }""");
		return path;
	}

	[Theory]
	[InlineData("""{ "url": 7 }""")]
	[InlineData("""{ "type": 5, "url": "http://localhost:1/x" }""")]
	[InlineData("""{ "type": "http", "url": "http://localhost:1/x", "disabled": "true" }""")]
	[InlineData("""{ "type": "http", "url": "http://localhost:1/x", "oauth": 1 }""")]
	[InlineData("""{ "type": "http", "url": ["http://localhost:1/x"] }""")]
	[InlineData("""{ "type": "http", "url": { "a": 1 } }""")]
	public void An_entry_with_a_value_of_the_wrong_kind_is_left_out_and_the_others_are_listed(string odd)
	{
		var store = new McpConfigStore(McpFile($$"""
			"before": { "type": "http", "url": "http://localhost:1/a" },
			"odd": {{odd}},
			"after": { "type": "sse", "url": "http://localhost:1/b", "disabled": true }
			"""));

		var listed = store.List();

		Assert.Equal(["before", "after"], listed.Select(e => e.Name));
		Assert.True(listed[0].Enabled);
		Assert.False(listed[1].Enabled);
		Assert.Equal(["before"], store.ToConfigs().Keys);
	}

	[Fact]
	public void Fields_that_are_missing_or_null_read_as_not_set()
	{
		var store = new McpConfigStore(McpFile("""
			"plain": { "url": "http://localhost:1/a" },
			"nulls": { "type": null, "url": "http://localhost:1/b", "disabled": null, "oauth": null }
			"""));

		var listed = store.List();

		Assert.Equal(["plain", "nulls"], listed.Select(e => e.Name));
		Assert.All(listed, e => Assert.True(e.Enabled));
		Assert.All(listed, e => Assert.False(e.OAuth));
	}

	// ---- a session file that cannot be read ----

	[Fact]
	public void A_session_file_that_cannot_be_read_is_left_out_of_the_list_and_the_others_are_listed()
	{
		if (OperatingSystem.IsWindows() || Environment.UserName == "root")
			return;

		var store = new SessionStore(Path.Combine(_root, "projects", "p"));
		SessionTestData.Exchanges(store, "good", 1);
		SessionTestData.Exchanges(store, "locked", 1);
		File.SetUnixFileMode(Path.Combine(store.Folder, "locked.jsonl"), UnixFileMode.None);

		var listed = store.List();

		Assert.Equal(["good"], listed.Select(s => s.Id));
	}
}
