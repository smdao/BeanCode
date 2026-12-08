using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A helper agent the host defined (<see cref="AgentClientOptions.Agents"/>) gets the shell when its tools name <c>run_shell_command</c> and the host turned the shell on: the same tool as the main agent's, so the
/// command reaches the host's executor, asks in Default mode and obeys a refusal, and is held back in Plan mode. A helper that does not name the shell never sees it, a host that did not turn the shell on or that
/// disallowed it gives none, and a helper never gets the tools of an MCP server.
/// </summary>
public class HelperAgentShellTests : IDisposable
{
	const string ShellName = "run_shell_command";

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-helper-shell-test-" + Guid.NewGuid().ToString("N"));

	public HelperAgentShellTests() => Directory.CreateDirectory(Path.Combine(_folder, "w"));

	public void Dispose() => Directory.Delete(_folder, true);

	sealed record Outcome(ScriptedModelChat Chat, List<ChatOptions?> Seen, FakeShellExecutor Shell, List<(string Tool, string? Reason)> Asked, List<AgentMessage> Messages)
	{
		/// <summary>The names of the tools the main agent's first model call was given.</summary>
		public List<string> MainTools => [.. Seen[0]!.Tools!.Select(tool => tool.Name)];

		/// <summary>The names of the tools the helper's first model call was given (the second call of the whole run).</summary>
		public List<string> HelperTools => [.. Seen[1]!.Tools!.Select(tool => tool.Name)];
	}

	/// <summary>An in-process tool, to show that a helper does not get the tools of a server.</summary>
	static McpSdkServer Server() => new(AIFunctionFactory.Create(() => "pong", "ping", "Answers pong."));

	/// <summary>
	/// Runs a prompt on a model that starts the helper <c>tester</c>, whose first call is the shell with the command <c>echo hi</c> (when <paramref name="helperCallsShell"/>), and then answers.
	/// <paramref name="beforeHelperCall"/> runs just before the helper's first call, to change the mode as a run does between its turns.
	/// </summary>
	async Task<Outcome> RunAsync(PermissionMode mode, IReadOnlyList<string>? helperTools, bool shellCommands = true, bool allow = true, bool helperCallsShell = true, IReadOnlyCollection<string>? disallowed = null, Action<AgentClient>? beforeHelperCall = null)
	{
		AgentClient? client = null;
		var seen = new List<ChatOptions?>();
		var chat = new ScriptedModelChat(
			options =>
			{
				seen.Add(options);
				return [new FunctionCallContent("a1", "Agent", new Dictionary<string, object?> { ["prompt"] = "run the build", ["subagent_type"] = "tester" })];
			},
			options =>
			{
				seen.Add(options);
				beforeHelperCall?.Invoke(client!);
				return helperCallsShell
					? [new FunctionCallContent("h1", ShellName, new Dictionary<string, object?> { ["command"] = "echo hi" })]
					: [new TextContent("Nothing to run.")];
			},
			options =>
			{
				seen.Add(options);
				return [new TextContent("The build ran.")];
			},
			options =>
			{
				seen.Add(options);
				return [new TextContent("Done.")];
			});
		var shell = new FakeShellExecutor();
		var asked = new List<(string Tool, string? Reason)>();
		client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = _folder,
			WorkspacePath = Path.Combine(_folder, "w"),
			PermissionMode = mode,
			ShellCommands = shellCommands,
			ShellExecutor = shell,
			DisallowedTools = disallowed ?? [],
			McpServers = new Dictionary<string, McpServerConfig> { ["app"] = Server() },
			Agents = new Dictionary<string, AgentDefinition> { ["tester"] = new("Runs the build and the tests.", "You run the build.", helperTools) },
			CanUseTool = (name, _, context, _) =>
			{
				lock (asked)
					asked.Add((name, context.Reason));
				return Task.FromResult<PermissionResult>(allow ? new PermissionResultAllow() : new PermissionResultDeny("Not now."));
			},
		});
		await using (client)
		{
			var messages = new List<AgentMessage>();
			await foreach (var message in client.QueryAsync("Build it"))
				messages.Add(message);

			Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
			return new Outcome(chat, seen, shell, asked, messages);
		}
	}

	[Fact]
	public async Task A_helper_that_names_the_shell_has_it_and_its_command_reaches_the_executor_of_the_host()
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, [ShellName, "Read"]);

		Assert.Contains(ShellName, outcome.HelperTools);
		Assert.Contains("Read", outcome.HelperTools);
		var request = Assert.Single(outcome.Shell.Requests);
		Assert.Equal("echo hi", request.Command);
		Assert.Empty(outcome.Asked);
	}

	[Fact]
	public async Task In_Default_mode_the_helpers_command_asks_for_approval_and_runs_when_it_is_allowed()
	{
		var outcome = await RunAsync(PermissionMode.Default, [ShellName]);

		Assert.Equal([(ShellName, "This tool changes things.")], outcome.Asked.Where(asked => asked.Tool == ShellName));
		Assert.Single(outcome.Shell.Requests);
	}

	[Fact]
	public async Task In_Default_mode_a_refusal_is_obeyed_and_the_command_never_reaches_the_executor()
	{
		var outcome = await RunAsync(PermissionMode.Default, [ShellName], allow: false);

		Assert.Contains(outcome.Asked, asked => asked.Tool == ShellName);
		Assert.Empty(outcome.Shell.Requests);
	}

	[Fact]
	public async Task In_Plan_mode_the_helpers_command_is_held_back_without_a_card_and_never_reaches_the_executor()
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, [ShellName], beforeHelperCall: client => client.PermissionMode = PermissionMode.Plan);

		Assert.Empty(outcome.Shell.Requests);
		Assert.Empty(outcome.Asked);
		Assert.Contains(outcome.Chat.Calls[2].SelectMany(m => m.Contents).OfType<FunctionResultContent>(), result => ((result.Result as string) ?? string.Empty).Contains("plan mode is on", StringComparison.Ordinal));
	}

	[Theory]
	[InlineData("Read")]
	[InlineData("Glob")]
	public async Task A_helper_that_does_not_name_the_shell_never_sees_it(string tool)
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, [tool], helperCallsShell: false);

		Assert.DoesNotContain(ShellName, outcome.HelperTools);
		Assert.Empty(outcome.Shell.Requests);
	}

	[Fact]
	public async Task A_helper_with_no_tools_listed_inherits_every_session_tool_except_the_ones_of_the_main_conversation_alone()
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, null, helperCallsShell: false);

		Assert.Contains(ShellName, outcome.HelperTools);
		Assert.Contains("Read", outcome.HelperTools);
		Assert.Contains("Write", outcome.HelperTools);
		// Claude CLI parity: every session tool, the tools of MCP servers too; only the ones of the main conversation alone stay out.
		Assert.Contains("mcp__app__ping", outcome.HelperTools);
		Assert.Contains("TaskUpdate", outcome.HelperTools);
		foreach (var never in new[] { "Agent", "SendMessage", "TodoWrite", "AskUserQuestion", "ExitPlanMode", "ScheduleWakeup" })
			Assert.DoesNotContain(never, outcome.HelperTools);
	}

	[Fact]
	public async Task A_helper_with_no_tools_listed_gets_no_shell_when_the_host_did_not_turn_it_on()
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, null, shellCommands: false, helperCallsShell: false);

		Assert.DoesNotContain(ShellName, outcome.HelperTools);
		Assert.Contains("Read", outcome.HelperTools);
	}

	[Fact]
	public async Task A_host_that_did_not_turn_the_shell_on_gives_the_helper_none_though_it_names_it()
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, [ShellName, "Read"], shellCommands: false, helperCallsShell: false);

		Assert.DoesNotContain(ShellName, outcome.HelperTools);
		Assert.Contains("Read", outcome.HelperTools);
	}

	[Fact]
	public async Task A_host_that_disallowed_the_shell_as_for_a_read_only_run_gives_the_helper_none()
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, [ShellName, "Read"], disallowed: [ShellName], helperCallsShell: false);

		Assert.DoesNotContain(ShellName, outcome.HelperTools);
	}

	[Fact]
	public async Task A_helper_never_gets_the_tools_of_an_mcp_server_even_when_it_names_one()
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, [ShellName, "mcp__app__ping"], helperCallsShell: false);

		Assert.Contains(ShellName, outcome.HelperTools);
		Assert.DoesNotContain(outcome.HelperTools, name => name.StartsWith("mcp__", StringComparison.Ordinal));
		Assert.Contains("mcp__app__ping", outcome.MainTools);
	}
}
