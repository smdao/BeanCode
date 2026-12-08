using System.Text.Json;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The trusted marker of a tool of the host's own (<c>AdditionalProperties["trusted"] = true</c> on a function of an in-process server): after the run read content from outside, a tool that changes things asks
/// again for approval unless it is trusted, and a trusted one does not (AC-011). Only that re-ask is lifted: a trusted tool that needs approval for its own reason still asks, its result is still wrapped as content
/// from outside and still makes the next untrusted tool ask, the shell still asks, Plan mode still holds it back, and a marker that is not <c>true</c> trusts nothing.
/// </summary>
public class TrustedToolTests : IDisposable
{
	const string AfterOutsideContent = "This follows content read from the web or a file.";
	const string ChangesThings = "This tool changes things.";

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-trusted-test-" + Guid.NewGuid().ToString("N"));

	public TrustedToolTests() => Directory.CreateDirectory(Path.Combine(_folder, "w"));

	public void Dispose() => Directory.Delete(_folder, true);

	/// <summary>A function of an in-process server with the properties the test gives it, answering a fixed text.</summary>
	sealed class HostTool(string name, string answer, IReadOnlyDictionary<string, object?> properties) : AIFunction
	{
		public override string Name => name;

		public override string Description => "A tool of the host.";

		public override JsonElement JsonSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

		public override IReadOnlyDictionary<string, object?> AdditionalProperties => properties;

		protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => new(answer);
	}

	static Dictionary<string, object?> Props(object? trusted = null, string? approval = null, bool readOnly = false)
	{
		var properties = new Dictionary<string, object?>();
		if (trusted is not null)
			properties["trusted"] = trusted;
		if (approval is not null)
			properties["approval"] = approval;
		if (readOnly)
			properties["readOnlyHint"] = true;
		return properties;
	}

	static IList<AIContent> Call(string id, string name) =>
		[new FunctionCallContent(id, name, name == "run_shell_command" ? new Dictionary<string, object?> { ["command"] = "echo hi" } : new Dictionary<string, object?>())];

	static IList<AIContent> Text(string text) => [new TextContent(text)];

	/// <summary>What one scripted run left behind: the cards the host was asked, with their reasons, the commands the shell ran and the messages of each model call.</summary>
	sealed record Outcome(List<(string Tool, string? Reason)> Asked, int ShellRuns, ScriptedModelChat Chat, List<AgentMessage> Messages)
	{
		public string ResultOf(string callId) =>
			Chat.Calls[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Where(r => r.CallId == callId).Select(r => r.Result as string ?? JsonSerializer.Serialize(r.Result)).Single();
	}

	/// <summary>Runs one prompt on a model that first reads content from outside (a read-only tool), then makes the calls given, one after the other, then answers.</summary>
	async Task<Outcome> RunAsync(PermissionMode mode, bool readFirst, params (string Id, string Tool)[] calls)
	{
		var tools = new AIFunction[]
		{
			new HostTool("reader", "page text", Props(readOnly: true)),
			new HostTool("trusted_allow", "clicked", Props(trusted: true, approval: "allow")),
			new HostTool("untrusted_allow", "changed", Props(approval: "allow")),
			new HostTool("trusted_asks", "sent", Props(trusted: true)),
			new HostTool("trusted_string", "tried", Props(trusted: "true", approval: "allow")),
			new HostTool("trusted_false", "tried", Props(trusted: false, approval: "allow")),
		};
		var replies = new List<Func<ChatOptions?, IList<AIContent>>>();
		if (readFirst)
			replies.Add(_ => Call("read", "mcp__app__reader"));
		replies.AddRange(calls.Select(call => (Func<ChatOptions?, IList<AIContent>>)(_ => Call(call.Id, call.Tool))));
		replies.Add(_ => Text("Done."));
		var chat = new ScriptedModelChat([.. replies]);
		var asked = new List<(string Tool, string? Reason)>();
		var shell = new FakeShellExecutor();
		await using var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = _folder,
			WorkspacePath = Path.Combine(_folder, "w"),
			PermissionMode = mode,
			ShellCommands = true,
			ShellExecutor = shell,
			McpServers = new Dictionary<string, McpServerConfig> { ["app"] = new McpSdkServer(tools) },
			CanUseTool = (name, _, context, _) =>
			{
				lock (asked)
					asked.Add((name, context.Reason));
				return Task.FromResult<PermissionResult>(new PermissionResultAllow());
			},
		});

		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync("Go"))
			messages.Add(message);

		Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
		return new Outcome(asked, shell.Requests.Count, chat, messages);
	}

	[Theory]
	[InlineData(PermissionMode.Default)]
	[InlineData(PermissionMode.AcceptEdits)]
	public async Task A_trusted_tool_that_asks_for_nothing_of_its_own_asks_no_card_after_outside_content_was_read(PermissionMode mode)
	{
		var outcome = await RunAsync(mode, readFirst: true, ("t", "mcp__app__trusted_allow"));

		Assert.Empty(outcome.Asked);
		Assert.Contains("clicked", outcome.ResultOf("t"));
	}

	[Theory]
	[InlineData(PermissionMode.Default)]
	[InlineData(PermissionMode.AcceptEdits)]
	public async Task An_untrusted_tool_with_approval_allow_still_asks_after_outside_content_with_the_reason_that_it_follows_it(PermissionMode mode)
	{
		var outcome = await RunAsync(mode, readFirst: true, ("u", "mcp__app__untrusted_allow"));

		Assert.Equal([("mcp__app__untrusted_allow", AfterOutsideContent)], outcome.Asked);
	}

	[Fact]
	public async Task The_shell_still_asks_after_outside_content_for_its_own_reason()
	{
		var outcome = await RunAsync(PermissionMode.Default, readFirst: true, ("s", "run_shell_command"));

		Assert.Equal([("run_shell_command", ChangesThings)], outcome.Asked);
		Assert.Equal(1, outcome.ShellRuns);
	}

	[Fact]
	public async Task A_trusted_tool_that_needs_approval_for_its_own_reason_still_asks()
	{
		var outcome = await RunAsync(PermissionMode.Default, readFirst: true, ("t", "mcp__app__trusted_asks"));

		Assert.Equal([("mcp__app__trusted_asks", ChangesThings)], outcome.Asked);
	}

	[Theory]
	[InlineData("mcp__app__trusted_string")]
	[InlineData("mcp__app__trusted_false")]
	public async Task A_marker_that_is_not_true_trusts_nothing(string tool)
	{
		var outcome = await RunAsync(PermissionMode.Default, readFirst: true, ("t", tool));

		Assert.Equal([(tool, AfterOutsideContent)], outcome.Asked);
	}

	[Fact]
	public async Task The_result_of_a_trusted_tool_is_still_wrapped_as_outside_content_and_still_makes_the_next_untrusted_tool_ask()
	{
		var outcome = await RunAsync(PermissionMode.Default, readFirst: false, ("t", "mcp__app__trusted_allow"), ("u", "mcp__app__untrusted_allow"));

		Assert.Equal([("mcp__app__untrusted_allow", AfterOutsideContent)], outcome.Asked);
		var result = outcome.Chat.Calls[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "t");
		var text = Assert.IsType<string>(result.Result);
		Assert.StartsWith("<untrusted_content>", text);
		Assert.Contains("clicked", text);
	}

	[Fact]
	public async Task Before_any_outside_content_was_read_neither_a_trusted_nor_an_untrusted_tool_with_approval_allow_asks()
	{
		var withMarker = await RunAsync(PermissionMode.Default, readFirst: false, ("t", "mcp__app__trusted_allow"));
		var withoutMarker = await RunAsync(PermissionMode.Default, readFirst: false, ("u", "mcp__app__untrusted_allow"));

		Assert.Empty(withMarker.Asked);
		Assert.Empty(withoutMarker.Asked);
	}

	[Fact]
	public async Task Plan_mode_still_holds_a_trusted_tool_back()
	{
		var outcome = await RunAsync(PermissionMode.Plan, readFirst: false, ("t", "mcp__app__trusted_allow"));

		Assert.Empty(outcome.Asked);
		Assert.Contains("plan mode is on", outcome.ResultOf("t"));
		Assert.DoesNotContain("clicked", outcome.ResultOf("t"));
	}

	[Fact]
	public async Task In_Bypass_mode_nothing_asks_whatever_the_marker_says()
	{
		var outcome = await RunAsync(PermissionMode.BypassPermissions, readFirst: true, ("u", "mcp__app__untrusted_allow"), ("t", "mcp__app__trusted_asks"), ("s", "run_shell_command"));

		Assert.Empty(outcome.Asked);
		Assert.Equal(1, outcome.ShellRuns);
	}
}
