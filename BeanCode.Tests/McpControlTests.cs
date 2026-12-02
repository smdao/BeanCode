using System.Text.Json.Nodes;
using BeanCode.Sdk;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A host can connect the MCP servers before the first query, connect one again, and read how each went; switching one off is the config store's job.
/// An in-process server stands for a server that connects, and an address nothing listens on for one that fails.
/// </summary>
public class McpControlTests : IDisposable
{
	// Nothing listens on port 1 of this machine: the connection is refused at once.
	const string Refused = "http://127.0.0.1:1/mcp";

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-mcp-test-" + Guid.NewGuid().ToString("N"));

	public McpControlTests() => Directory.CreateDirectory(_folder);

	public void Dispose() => Directory.Delete(_folder, true);

	static McpSdkServer Files() => new(AIFunctionFactory.Create(() => "pong", "ping", "Answers pong."));

	static Dictionary<string, McpServerConfig> Servers() => new() { ["files"] = Files(), ["down"] = new McpHttpServer(Refused) };

	AgentClient NewClient(IReadOnlyDictionary<string, McpServerConfig>? servers) => new(new AgentClientOptions
	{
		ChatClient = new NoModelChat(),
		DataPath = _folder,
		WorkspacePath = Path.Combine(_folder, "w"),
		McpServers = servers,
	});

	[Fact]
	public async Task Connecting_gives_one_status_per_server_in_the_order_of_the_options()
	{
		await using var client = NewClient(Servers());
		Assert.Empty(client.McpStatus);

		var status = await client.ConnectMcpAsync();

		Assert.Equal(["files", "down"], status.Select(s => s.Name));
		var files = status[0];
		Assert.True(files.Connected);
		Assert.Equal(1, files.ToolCount);
		Assert.Equal(["ping"], files.ToolNames);
		var down = status[1];
		Assert.False(down.Connected);
		Assert.False(string.IsNullOrWhiteSpace(down.Error));
		Assert.Equal(status, client.McpStatus);
		Assert.Contains("mcp__files__ping", client.OfferedToolNames());
	}

	[Fact]
	public async Task A_second_connect_changes_nothing()
	{
		await using var client = NewClient(Servers());
		var first = await client.ConnectMcpAsync();

		var second = await client.ConnectMcpAsync();

		Assert.Equal(2, second.Count);
		Assert.Same(first[0], second[0]);
		Assert.Same(first[1], second[1]);
	}

	[Fact]
	public async Task A_client_without_servers_connects_to_nothing()
	{
		await using var client = NewClient(null);

		Assert.Empty(await client.ConnectMcpAsync());
		Assert.Empty(client.McpServerNames);
	}

	[Fact]
	public async Task Reconnecting_one_server_replaces_its_status_and_keeps_the_others()
	{
		await using var client = NewClient(Servers());
		var before = await client.ConnectMcpAsync();

		var status = await client.ReconnectMcpServerAsync("down");

		Assert.Equal("down", status.Name);
		Assert.False(status.Connected);
		Assert.NotSame(before[1], status);
		var after = client.McpStatus;
		Assert.Equal(["files", "down"], after.Select(s => s.Name));
		Assert.Same(before[0], after[0]);
		Assert.Same(status, after[1]);
	}

	[Fact]
	public async Task Reconnecting_a_server_that_connects_gives_its_tools_again()
	{
		await using var client = NewClient(Servers());
		var before = await client.ConnectMcpAsync();

		var status = await client.ReconnectMcpServerAsync("files");

		Assert.True(status.Connected);
		Assert.NotSame(before[0], status);
		Assert.Equal(before[0].ToolNames, status.ToolNames);
		Assert.Same(before[1], client.McpStatus[1]);
		Assert.Contains("mcp__files__ping", client.OfferedToolNames());
	}

	[Fact]
	public async Task Reconnecting_before_anything_is_connected_connects_every_server()
	{
		await using var client = NewClient(Servers());

		var status = await client.ReconnectMcpServerAsync("files");

		Assert.True(status.Connected);
		Assert.Equal(["files", "down"], client.McpStatus.Select(s => s.Name));
	}

	[Theory]
	[InlineData("missing")]
	[InlineData("FILES")]
	public async Task An_unknown_server_name_is_an_argument_error(string name)
	{
		await using var client = NewClient(Servers());

		await Assert.ThrowsAsync<ArgumentException>(() => client.ReconnectMcpServerAsync(name));
		Assert.Empty(client.McpStatus);
	}

	[Fact]
	public async Task A_missing_name_is_an_argument_error()
	{
		await using var client = NewClient(Servers());

		await Assert.ThrowsAsync<ArgumentNullException>(() => client.ReconnectMcpServerAsync(null!));
		await Assert.ThrowsAsync<ArgumentException>(() => client.ReconnectMcpServerAsync(""));
	}

	[Fact]
	public async Task A_cancelled_connect_leaves_nothing_half_connected()
	{
		await using var hub = new McpHub();
		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hub.ConnectAsync(Servers(), cancelled.Token));

		Assert.Empty(hub.Status);
		Assert.Empty(hub.Tools);
		// Because nothing is remembered as connected, the next try connects again.
		Assert.True(await hub.ConnectAsync(Servers(), CancellationToken.None));
		Assert.Equal(2, hub.Status.Count);
	}

	[Fact]
	public async Task Switching_a_server_off_in_the_config_store_leaves_it_out_of_the_servers_of_the_next_client()
	{
		var store = new McpConfigStore(Path.Combine(_folder, "mcp.json"));
		store.Save(new McpServerEntry("alpha", Refused));
		store.Save(new McpServerEntry("beta", Refused));
		Assert.Equal(["alpha", "beta"], store.ToConfigs().Keys.Order());

		store.SetEnabled("alpha", false);

		Assert.Equal(["beta"], store.ToConfigs().Keys);
		var listed = store.List().Single(e => e.Name == "alpha");
		Assert.False(listed.Enabled);
		Assert.True(JsonNode.Parse(File.ReadAllText(store.Path))!["mcpServers"]!["alpha"]!["disabled"]!.GetValue<bool>());
		await using var client = NewClient(store.ToConfigs());
		Assert.Equal(["beta"], client.McpServerNames);
		await Assert.ThrowsAsync<ArgumentException>(() => client.ReconnectMcpServerAsync("alpha"));

		store.SetEnabled("alpha", true);

		Assert.Equal(["alpha", "beta"], store.ToConfigs().Keys.Order());
	}
}
