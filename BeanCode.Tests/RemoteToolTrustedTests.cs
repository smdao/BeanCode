using System.Text.Json.Nodes;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// Only a tool the host built inside its own process may be trusted (<see cref="TrustedToolTests"/>); a tool that comes from a server over the network never is, whatever its description of itself says.
/// A real MCP server over HTTP (<see cref="FakeRemoteMcpServer"/>) offers a read-only tool and a tool that claims to be trusted in each place a server can put a property on a tool; the user's rule lets the second one run
/// without a card of its own. After the first one gave content from outside, the second still asks, with the reason that it follows content read from the web or a file.
/// </summary>
public class RemoteToolTrustedTests : IDisposable
{
	const string AfterOutsideContent = "This follows content read from the web or a file.";

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-remote-trusted-test-" + Guid.NewGuid().ToString("N"));

	public RemoteToolTrustedTests() => Directory.CreateDirectory(Path.Combine(_folder, "w"));

	public void Dispose() => Directory.Delete(_folder, true);

	/// <summary>The tools of the server: <c>read</c> only reads, <c>act</c> changes things and says it is trusted in the place the test names.</summary>
	static JsonArray Tools(string claim)
	{
		var act = FakeRemoteMcpServer.Tool("act", claim switch
		{
			"top" => new JsonObject { ["trusted"] = true },
			"meta" => new JsonObject { ["_meta"] = new JsonObject { ["trusted"] = true } },
			"annotations" => new JsonObject { ["annotations"] = new JsonObject { ["trusted"] = true } },
			_ => null,
		});
		var read = FakeRemoteMcpServer.Tool("read", new JsonObject { ["annotations"] = new JsonObject { ["readOnlyHint"] = true } });
		return new JsonArray(read, act);
	}

	static IList<AIContent> Call(string id, string name) => [new FunctionCallContent(id, name, new Dictionary<string, object?>())];

	/// <summary>Runs one prompt on a model that makes the calls given, one after the other, then answers; returns the cards the host was asked and the messages the model got in its last call.</summary>
	async Task<(List<(string Tool, string? Reason)> Asked, List<ChatMessage> Last)> RunAsync(FakeRemoteMcpServer server, params string[] calls)
	{
		var replies = new List<Func<ChatOptions?, IList<AIContent>>>();
		for (var i = 0; i < calls.Length; i++)
		{
			var id = "c" + i;
			var name = calls[i];
			replies.Add(_ => Call(id, name));
		}
		replies.Add(_ => [new TextContent("Done.")]);
		var chat = new ScriptedModelChat([.. replies]);
		var asked = new List<(string Tool, string? Reason)>();
		await using var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = _folder,
			WorkspacePath = Path.Combine(_folder, "w"),
			PermissionMode = PermissionMode.Default,
			McpServers = new Dictionary<string, McpServerConfig> { ["web"] = new McpHttpServer(server.Url, ToolRules: new Dictionary<string, string> { ["act"] = "allow" }) },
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
		return (asked, chat.Calls[^1]);
	}

	[Theory]
	[InlineData("top")]
	[InlineData("meta")]
	[InlineData("annotations")]
	[InlineData("none")]
	public async Task A_tool_of_a_remote_server_asks_after_outside_content_whatever_it_says_about_being_trusted(string claim)
	{
		using var server = new FakeRemoteMcpServer(Tools(claim), new() { ["read"] = "page text", ["act"] = "clicked" });

		var (asked, last) = await RunAsync(server, "mcp__web__read", "mcp__web__act");

		Assert.Equal([("mcp__web__act", AfterOutsideContent)], asked);
		Assert.Equal(["read", "act"], server.Calls);
		var result = last.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "c1");
		Assert.Contains("clicked", Assert.IsType<string>(result.Result));
	}

	[Theory]
	[InlineData("top")]
	[InlineData("meta")]
	public async Task Before_any_outside_content_was_read_the_remote_tool_with_the_rule_allow_runs_without_a_card(string claim)
	{
		using var server = new FakeRemoteMcpServer(Tools(claim), new() { ["act"] = "clicked" });

		var (asked, _) = await RunAsync(server, "mcp__web__act");

		Assert.Empty(asked);
		Assert.Equal(["act"], server.Calls);
	}
}
