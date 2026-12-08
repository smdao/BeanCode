using BeanCode.Cli;
using BeanCode.Sdk;
using BeanCode.Shell;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>run_shell_command (BeanCode.Shell): runs in the workspace, hides secrets, stops on time, and is offered only when the host turns shell on.</summary>
public class ShellToolTests
{
	static string NewFolder()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-shell-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	[Fact]
	public async Task A_command_runs_in_the_workspace_and_reports_its_exit_code()
	{
		var folder = NewFolder();
		try
		{
			await File.WriteAllTextAsync(Path.Combine(folder, "marker.txt"), "x");
			var listing = await ShellTool.RunAsync(new ProcessShellExecutor(), folder, OperatingSystem.IsWindows() ? "dir /b" : "ls", 30, CancellationToken.None);
			Assert.StartsWith("Exit code: 0", listing);
			Assert.Contains("marker.txt", listing);

			var failing = await ShellTool.RunAsync(new ProcessShellExecutor(), folder, "exit 3", 30, CancellationToken.None);
			Assert.StartsWith("Exit code: 3", failing);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task Secret_variables_never_reach_the_command()
	{
		if (OperatingSystem.IsWindows())
			return;
		var folder = NewFolder();
		Environment.SetEnvironmentVariable("BEANCODE_TEST_API_KEY", "sk-should-not-leak");
		Environment.SetEnvironmentVariable("BEANCODE_TEST_PLAIN", "visible");
		try
		{
			var output = await ShellTool.RunAsync(new ProcessShellExecutor(), folder, "echo \"[$BEANCODE_TEST_API_KEY][$BEANCODE_TEST_PLAIN]\"", 30, CancellationToken.None);
			Assert.Contains("[][visible]", output);
			Assert.DoesNotContain("sk-should-not-leak", output);
		}
		finally
		{
			Environment.SetEnvironmentVariable("BEANCODE_TEST_API_KEY", null);
			Environment.SetEnvironmentVariable("BEANCODE_TEST_PLAIN", null);
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_command_that_runs_too_long_is_stopped()
	{
		if (OperatingSystem.IsWindows())
			return;
		var folder = NewFolder();
		try
		{
			var output = await ShellTool.RunAsync(new ProcessShellExecutor(), folder, "sleep 30", 1, CancellationToken.None);
			Assert.StartsWith("Error: the command ran longer than 1 s", output);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task The_tool_is_offered_only_when_the_host_turns_shell_on()
	{
		var folder = NewFolder();
		try
		{
			await using (var off = new BeanCode.Sdk.AgentClient(new BeanCode.Sdk.AgentClientOptions { ChatClient = new NoModelChat(), DataPath = folder, WorkspacePath = Path.Combine(folder, "w") }))
				Assert.DoesNotContain(ShellTool.Name, off.OfferedToolNames());
			await using var on = new BeanCode.Sdk.AgentClient(new BeanCode.Sdk.AgentClientOptions { ChatClient = new NoModelChat(), DataPath = folder, WorkspacePath = Path.Combine(folder, "w"), ShellCommands = true });
			Assert.Contains(ShellTool.Name, on.OfferedToolNames());
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	static AgentClientOptions HostShellOptions(string folder, FakeShellExecutor executor, bool shellCommands = true, IChatClient? chat = null,
		PermissionMode mode = PermissionMode.Default, CanUseToolCallback? canUseTool = null) => new()
	{
		ChatClient = chat ?? new NoModelChat(),
		DataPath = folder,
		WorkspacePath = Path.Combine(folder, "w"),
		ShellCommands = shellCommands,
		ShellExecutor = executor,
		PermissionMode = mode,
		CanUseTool = canUseTool,
	};

	static IList<AIContent> ShellCall(string command) =>
		[new FunctionCallContent("c1", ShellTool.Name, new Dictionary<string, object?> { ["command"] = command })];

	static async Task<List<AgentMessage>> QueryAsync(AgentClient client, string prompt)
	{
		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync(prompt))
			messages.Add(message);
		return messages;
	}

	[Fact]
	public async Task The_host_executor_runs_the_command_in_the_workspace_folder()
	{
		var folder = NewFolder();
		try
		{
			var executor = new FakeShellExecutor("hi\n", 0);
			await using var client = new AgentClient(HostShellOptions(folder, executor, mode: PermissionMode.BypassPermissions));

			var text = await client.CallToolAsync(ShellTool.Name, """{"command":"echo hi"}""");

			var request = Assert.Single(executor.Requests);
			Assert.Equal("echo hi", request.Command);
			Assert.Equal(client.Workspace.Root, request.WorkingDirectory);
			// The output comes from outside, so the model receives it marked as untrusted.
			Assert.NotNull(text);
			Assert.Contains("Exit code: 0\nhi", text);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_command_called_directly_is_asked_for_like_one_the_model_asks_for()
	{
		var folder = NewFolder();
		try
		{
			var executor = new FakeShellExecutor();
			var asked = new List<string>();
			await using var client = new AgentClient(HostShellOptions(folder, executor, canUseTool: (tool, _, _, _) =>
			{
				asked.Add(tool);
				return Task.FromResult<PermissionResult>(new PermissionResultDeny("Not now."));
			}));

			var text = await client.CallToolAsync(ShellTool.Name, """{"command":"echo hi"}""");

			Assert.Equal([ShellTool.Name], asked);
			Assert.Empty(executor.Requests);
			Assert.Contains("User declined to run run_shell_command", text);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_verbatim_denial_gives_the_model_the_message_alone_and_the_call_does_not_run()
	{
		var folder = NewFolder();
		try
		{
			var executor = new FakeShellExecutor();
			await using var client = new AgentClient(HostShellOptions(folder, executor, canUseTool: (_, _, _, _) =>
				Task.FromResult<PermissionResult>(new PermissionResultDeny("Ask the user in your own words and end your turn.", Verbatim: true))));

			var text = await client.CallToolAsync(ShellTool.Name, """{"command":"echo hi"}""");

			Assert.Equal("Ask the user in your own words and end your turn.", text);
			Assert.Empty(executor.Requests);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task With_shell_commands_off_the_tool_is_not_offered_and_the_executor_is_never_called()
	{
		var folder = NewFolder();
		try
		{
			var executor = new FakeShellExecutor();
			await using var client = new AgentClient(HostShellOptions(folder, executor, shellCommands: false, mode: PermissionMode.BypassPermissions));

			Assert.DoesNotContain(ShellTool.Name, client.OfferedToolNames());
			Assert.Null(await client.CallToolAsync(ShellTool.Name, """{"command":"echo hi"}"""));
			Assert.Empty(executor.Requests);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_command_the_user_refuses_never_reaches_the_executor()
	{
		var folder = NewFolder();
		try
		{
			var executor = new FakeShellExecutor();
			var asked = new List<string>();
			var chat = new ScriptedModelChat(_ => ShellCall("echo hi"), _ => [new TextContent("I did not run it.")]);
			await using var client = new AgentClient(HostShellOptions(folder, executor, chat: chat, canUseTool: (tool, _, _, _) =>
			{
				asked.Add(tool);
				return Task.FromResult<PermissionResult>(new PermissionResultDeny("Not now."));
			}));

			var messages = await QueryAsync(client, "Run echo hi");

			Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
			Assert.Equal([ShellTool.Name], asked);
			Assert.Empty(executor.Requests);
			var toolResult = Assert.Single(messages.OfType<UserMessage>().SelectMany(m => m.Content).OfType<ToolResultBlock>());
			Assert.True(toolResult.Declined);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_command_the_user_allows_runs_once_through_the_executor()
	{
		var folder = NewFolder();
		try
		{
			var executor = new FakeShellExecutor("hi\n", 0);
			var asked = 0;
			var chat = new ScriptedModelChat(_ => ShellCall("echo hi"), _ => [new TextContent("It printed hi.")]);
			await using var client = new AgentClient(HostShellOptions(folder, executor, chat: chat, canUseTool: (_, _, _, _) =>
			{
				asked++;
				return Task.FromResult<PermissionResult>(new PermissionResultAllow());
			}));

			var messages = await QueryAsync(client, "Run echo hi");

			Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
			Assert.Equal(1, asked);
			var request = Assert.Single(executor.Requests);
			Assert.Equal("echo hi", request.Command);
			Assert.Equal(client.Workspace.Root, request.WorkingDirectory);
			var toolResult = Assert.Single(messages.OfType<UserMessage>().SelectMany(m => m.Content).OfType<ToolResultBlock>());
			Assert.False(toolResult.IsError);
			Assert.Contains("Exit code: 0", toolResult.Content);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}
}
