using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace BeanCode.Harness.Mcp;

/// <summary>Connects to the configured MCP servers and turns their tools into agent tools.</summary>
sealed class McpHub : IAsyncDisposable
{
	static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
	static readonly BeanCode.Harness.Core.Diagnostics.DebugLogger Log = BeanCode.Harness.Core.Diagnostics.DebugLogger.Create("mcp");

	/// <summary>The property of an in-process tool that marks it as the host's own: it does not ask again after the run read content from outside (the tool wrapper reads it).</summary>
	internal const string TrustedProperty = "trusted";

	// What one server gave when it was connected: its status and its tools. The connection of an HTTP server is kept by name in _clients.
	sealed record ServerState(string Name, McpServerStatus Status, IReadOnlyList<AIFunction> Tools);

	readonly Dictionary<string, McpClient> _clients = new(StringComparer.Ordinal);
	readonly List<ServerState> _servers = [];
	string? _connectedFor;

	public IReadOnlyList<AIFunction> Tools { get; private set; } = [];

	public IReadOnlyList<McpServerStatus> Status { get; private set; } = [];

	/// <summary>Connects once per configuration. Returns true when the set of tools changed.</summary>
	public async Task<bool> ConnectAsync(IReadOnlyDictionary<string, McpServerConfig>? servers, CancellationToken ct)
	{
		// A host builds its options again before every query; reconnect only when the servers themselves changed.
		var signature = Signature(servers);
		if (signature == _connectedFor)
			return false;
		var hadTools = Tools.Count > 0;
		await DisposeAsync().ConfigureAwait(false);
		_connectedFor = signature;
		if (servers is not { Count: > 0 })
			return hadTools;

		try
		{
			foreach (var (name, config) in servers)
				_servers.Add(await ConnectServerAsync(name, config, ct).ConfigureAwait(false));
		}
		catch (OperationCanceledException)
		{
			// Half connected is not connected: forget it, so the next call connects again.
			await DisposeAsync().ConfigureAwait(false);
			throw;
		}
		Publish();
		return true;
	}

	/// <summary>
	/// Connects one server again and leaves the others as they are: its connection is closed and opened anew, and its tools and its status are replaced.
	/// When nothing is connected for <paramref name="servers"/> yet, all of them are connected, this one included.
	/// </summary>
	/// <exception cref="ArgumentException"><paramref name="name"/> is not one of <paramref name="servers"/>.</exception>
	public async Task ReconnectAsync(IReadOnlyDictionary<string, McpServerConfig>? servers, string name, CancellationToken ct)
	{
		if (servers is null || !servers.TryGetValue(name, out var config))
			throw new ArgumentException($"There is no MCP server named '{name}'.", nameof(name));
		if (Signature(servers) != _connectedFor)
		{
			await ConnectAsync(servers, ct).ConfigureAwait(false);
			return;
		}
		await CloseAsync(name).ConfigureAwait(false);
		ServerState state;
		try
		{
			state = await ConnectServerAsync(name, config, ct).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			// The old connection is closed and the new one is not open: forget everything, so the next call connects again.
			await DisposeAsync().ConfigureAwait(false);
			throw;
		}
		var at = _servers.FindIndex(s => s.Name == name);
		if (at >= 0)
			_servers[at] = state;
		else
			_servers.Add(state);
		Publish();
	}

	/// <summary>Connects to one server and lists its tools. A server that cannot be reached is a status with the error, not an exception; only a cancelled <paramref name="ct"/> throws.</summary>
	async Task<ServerState> ConnectServerAsync(string name, McpServerConfig config, CancellationToken ct)
	{
		if (config is McpSdkServer inProcess)
			return new ServerState(name,
				new McpServerStatus(name, true, inProcess.Tools.Count, null, [.. inProcess.Tools.Select(t => t.Name)], [.. inProcess.Tools.Select(Describe)]),
				[.. inProcess.Tools.Select(t => (AIFunction)new McpTool(Safe(name), t, null))]);
		try
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
			timeout.CancelAfter(ConnectTimeout);
			var client = await McpClient.CreateAsync(CreateTransport(name, config), cancellationToken: timeout.Token).ConfigureAwait(false);
			_clients[name] = client;
			var listed = await client.ListToolsAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
			var rules = (config as McpHttpServer)?.ToolRules;
			var offered = listed.Where(t => RuleOf(rules, t.Name) != "block").ToList();
			return new ServerState(name,
				new McpServerStatus(name, true, offered.Count, null, [.. offered.Select(t => t.Name)], [.. listed.Select(t => Describe(t))]),
				[.. offered.Select(t => (AIFunction)new McpTool(Safe(name), t, RuleOf(rules, t.Name)))]);
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
		{
			return new ServerState(name, new McpServerStatus(name, false, 0, ex.GetBaseException().Message), []);
		}
	}

	/// <summary>Makes <see cref="Tools"/> and <see cref="Status"/> what the servers gave, in the order of the configuration.</summary>
	void Publish()
	{
		Tools = [.. _servers.SelectMany(s => s.Tools)];
		Status = [.. _servers.Select(s => s.Status)];
	}

	/// <summary>Closes the connection of one server, if it has one.</summary>
	async Task CloseAsync(string name)
	{
		if (!_clients.Remove(name, out var client))
			return;
		try
		{
			await client.DisposeAsync().ConfigureAwait(false);
		}
		catch (Exception)
		{
		}
	}

	/// <summary>Connects to one server and lists its tools, then disconnects: the "Test" button of a server list.</summary>
	public static async Task<McpServerStatus> TestAsync(string name, McpServerConfig config, CancellationToken ct)
	{
		if (config is McpSdkServer inProcess)
			return new McpServerStatus(name, true, inProcess.Tools.Count, null, [.. inProcess.Tools.Select(t => t.Name)], [.. inProcess.Tools.Select(Describe)]);
		try
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
			timeout.CancelAfter(ConnectTimeout);
			await using var client = await McpClient.CreateAsync(CreateTransport(name, config), cancellationToken: timeout.Token).ConfigureAwait(false);
			var listed = await client.ListToolsAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
			return new McpServerStatus(name, true, listed.Count, null, [.. listed.Select(t => t.Name)], [.. listed.Select(t => Describe(t))]);
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
		{
			return new McpServerStatus(name, false, 0, ex is OperationCanceledException ? "No answer within 30 seconds." : ex.GetBaseException().Message);
		}
	}

	static McpToolInfo Describe(AIFunction tool) => new(tool.Name, tool.Description ?? "", McpTool.ReadOnly(tool));

	/// <summary>The rule for a tool (<c>ask</c>, <c>allow</c> or <c>block</c>), or null when the user set none.</summary>
	static string? RuleOf(IReadOnlyDictionary<string, string>? rules, string tool) =>
		rules is not null && rules.TryGetValue(tool, out var rule) && rule.Trim().ToLowerInvariant() is "ask" or "allow" or "block" ? rule.Trim().ToLowerInvariant() : null;

	static string? Signature(IReadOnlyDictionary<string, McpServerConfig>? servers) =>
		servers is not { Count: > 0 } ? null : string.Join("\n", servers.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => s.Key + "=" + s.Value switch
		{
			McpHttpServer http => $"http {http.Url} {string.Join(",", (http.Headers ?? new Dictionary<string, string>()).Select(h => h.Key + ":" + h.Value))} {http.OAuth is not null} {string.Join(",", (http.ToolRules ?? new Dictionary<string, string>()).OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Key + "=" + r.Value))}",
			// In-process tools are objects: a new list is a new server.
			McpSdkServer inProcess => $"sdk {string.Join(",", inProcess.Tools.Select(t => t.Name + "#" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(t)))}",
			McpStdioServer stdio => $"stdio {stdio.Command} [{string.Join("\u0001", stdio.Args ?? [])}] {string.Join(",", (stdio.Env ?? new Dictionary<string, string>()).OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "=" + e.Value))} {stdio.Cwd}",
			_ => "?",
		}));

	static IClientTransport CreateTransport(string name, McpServerConfig config) => config switch
	{
		McpHttpServer http => new HttpClientTransport(new HttpClientTransportOptions
		{
			Name = name,
			Endpoint = new Uri(http.Url),
			AdditionalHeaders = http.Headers?.ToDictionary(kv => kv.Key, kv => kv.Value),
			OAuth = http.OAuth is not { } oauth ? null : new ClientOAuthOptions
			{
				RedirectUri = oauth.RedirectUri,
				AuthorizationRedirectDelegate = (authorize, redirect, token) => oauth.Authorize(authorize, redirect, token),
				DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = oauth.ClientName },
				TokenCache = oauth.TokenCache,
			},
		}),
		McpStdioServer stdio => OperatingSystem.IsIOS() || OperatingSystem.IsAndroid() || OperatingSystem.IsTvOS()
			? throw new PlatformNotSupportedException("An MCP server that is a program cannot run on this platform.")
			: new StdioClientTransport(new StdioClientTransportOptions
			{
				Name = name,
				Command = stdio.Command,
				Arguments = [.. stdio.Args ?? []],
				WorkingDirectory = stdio.Cwd,
				EnvironmentVariables = stdio.Env?.ToDictionary(kv => kv.Key, kv => (string?)kv.Value),
				// What the server prints on stderr goes to the diagnostic log (--debug, BEANCODE_DEBUG_LOG_FILE), never to the screen.
				StandardErrorLines = line => Log.Debug($"[{name}] {line}"),
			}),
		_ => throw new NotSupportedException("Unknown MCP server type."),
	};

	static string Safe(string name) => new([.. name.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_')]);

	public async ValueTask DisposeAsync()
	{
		foreach (var name in _clients.Keys.ToList())
			await CloseAsync(name).ConfigureAwait(false);
		_servers.Clear();
		Tools = [];
		Status = [];
		_connectedFor = null;
	}

	/// <summary>An MCP tool under the name <c>mcp__SERVER__TOOL</c>, returning the text the server sent back.</summary>
	sealed class McpTool(string server, AIFunction inner, string? rule) : DelegatingAIFunction(inner)
	{
		public override string Name { get; } = $"mcp__{server}__{inner.Name}";

		// Apple's model names every untitled object "Object"; two tools with the same name for their arguments make it fail
		// without an answer. Every MCP tool gets titles of its own, as the built-in tools do.
		public override JsonElement JsonSchema { get; } = ToolFunction.AddObjectTitles($"mcp__{server}__{inner.Name}", inner.JsonSchema.GetRawText());

		// A tool that only reads (the server says so, or an in-process tool is marked readOnlyHint) runs without asking.
		// The user's rule decides whether it asks: "approval" is "ask" or "allow" (nothing when there is no rule).
		public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } = Properties(inner, rule);

		static IReadOnlyDictionary<string, object?> Properties(AIFunction tool, string? rule)
		{
			var properties = new Dictionary<string, object?>(tool.AdditionalProperties);
			// Only a tool the host built inside its own process may call itself trusted; a server over the network cannot.
			if (tool is McpClientTool)
				properties.Remove(TrustedProperty);
			if (ReadOnly(tool))
				properties["readOnlyHint"] = true;
			if (rule is "ask" or "allow")
				properties["approval"] = rule;
			return properties;
		}

		internal static bool ReadOnly(AIFunction tool) =>
			tool is McpClientTool remote ? remote.ProtocolTool.Annotations?.ReadOnlyHint == true
			: tool.AdditionalProperties.TryGetValue("readOnlyHint", out var hint) && hint is true;

		protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
		{
			var result = await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
			// A function of an in-process server that gives pictures with its text says so with this type: it goes on as it is.
			if (result is ToolResultWithImages)
				return result;
			// A function of an in-process server returns plain JSON: a string is the text itself.
			if (result is JsonElement { ValueKind: JsonValueKind.String } plain)
				return plain.GetString();
			// The server answers with a list of content parts (or a whole call result); the model only needs the text.
			if (result is TextContent single)
				return single.Text;
			if (result is IEnumerable<AIContent> contents && contents.OfType<TextContent>().Select(t => t.Text).ToList() is { Count: > 0 } texts)
				return string.Join("\n", texts);
			var failed = false;
			JsonElement? parts = null;
			if (result is JsonElement { ValueKind: JsonValueKind.Array } array)
				parts = array;
			else if (result is JsonElement { ValueKind: JsonValueKind.Object } element && element.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
			{
				parts = content;
				failed = element.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;
			}
			if (parts is { } list)
			{
				var text = new StringBuilder();
				foreach (var item in list.EnumerateArray())
					if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
						text.AppendLine(t.GetString());
				if (text.Length > 0)
					return (failed ? "Error: " : "") + text.ToString().TrimEnd();
			}
			return result;
		}
	}
}
