using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeanCode.Sdk;

/// <summary>An MCP server the user added, as a server list shows it.</summary>
/// <param name="Url">Where it answers (streamable HTTP or SSE).</param>
/// <param name="Headers">Sent with every request, for example an <c>Authorization</c> header with a token.</param>
/// <param name="Enabled">Switched off servers stay in the list but are not connected.</param>
/// <param name="OAuth">The server asks the user to sign in (the MCP authorization flow) instead of taking a fixed token.</param>
/// <param name="ToolRules">What the user decided for single tools: <c>ask</c>, <c>allow</c> or <c>block</c>, see <see cref="McpHttpServer.ToolRules"/>.</param>
public sealed record McpServerEntry(string Name, string Url, IReadOnlyDictionary<string, string>? Headers = null, bool Enabled = true, bool OAuth = false,
	IReadOnlyDictionary<string, string>? ToolRules = null);

/// <summary>
/// The MCP servers a user added, kept in one JSON file in the same shape as Claude's <c>.mcp.json</c>:
/// <c>{"mcpServers": {"NAME": {"type": "http", "url": "...", "headers": {...}}}}</c>. Two fields of this app are added to an entry:
/// <c>"disabled": true</c> and <c>"oauth": true</c>, and one more holds the rules for single tools: <c>"toolRules": {"send_email": "ask", "delete": "block"}</c>. A file copied from Claude Code works here, apart from servers
/// that are started as a program (<c>command</c>): only servers reached by URL are supported, and an entry without one is kept in the file but not listed.
/// </summary>
public sealed class McpConfigStore(string path)
{
	static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
	readonly object _gate = new();

	public string Path { get; } = path;

	/// <summary>Raised after a server is added, changed or removed.</summary>
	public event Action? Changed;

	/// <summary>
	/// The servers of the file, in its order. The file is edited by hand, so an entry that is not usable is left out and the others are listed: one that is not an object, has no URL, is not an
	/// <c>http</c> or <c>sse</c> server, or has a value of the wrong kind (<c>"disabled": "true"</c>, <c>"url": 7</c>).
	/// </summary>
	public IReadOnlyList<McpServerEntry> List()
	{
		var list = new List<McpServerEntry>();
		foreach (var (name, node) in Servers(Read()))
		{
			if (node is not JsonObject server)
				continue;
			if (!TryString(server, "type", out var type) || !TryString(server, "url", out var url) || !TryBool(server, "disabled", out var disabled) || !TryBool(server, "oauth", out var oauth))
				continue;
			if ((type ?? "http") is not ("http" or "sse") || string.IsNullOrWhiteSpace(url))
				continue;
			var headers = server["headers"] is JsonObject h ? h.Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => kv.Value!.ToString()) : null;
			var rules = server["toolRules"] is JsonObject r ? r.Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => kv.Value!.ToString()) : null;
			list.Add(new McpServerEntry(name, url, headers, !disabled, oauth, rules is { Count: > 0 } ? rules : null));
		}
		return list;
	}

	/// <summary>Reads a field that should be a string. A field that is not there, or is null, gives null and true; one of another kind gives false.</summary>
	static bool TryString(JsonObject server, string key, out string? value)
	{
		value = null;
		return server[key] is not { } node || (node is JsonValue v && v.TryGetValue(out value));
	}

	/// <summary>Reads a field that should be true or false. A field that is not there, or is null, gives false and true; one of another kind gives false.</summary>
	static bool TryBool(JsonObject server, string key, out bool value)
	{
		value = false;
		return server[key] is not { } node || (node is JsonValue v && v.TryGetValue(out value));
	}

	/// <summary>Adds a server, or replaces the one with that name.</summary>
	public void Save(McpServerEntry entry)
	{
		var name = SafeName(entry.Name);
		if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
			throw new ArgumentException("The server address must start with https:// (or http:// for a server on this computer).");
		Update(servers =>
		{
			var server = new JsonObject { ["type"] = "http", ["url"] = entry.Url.Trim() };
			if (entry.Headers is { Count: > 0 } headers)
				server["headers"] = new JsonObject(headers.Select(h => KeyValuePair.Create(h.Key, (JsonNode?)JsonValue.Create(h.Value))));
			if (!entry.Enabled)
				server["disabled"] = true;
			if (entry.OAuth)
				server["oauth"] = true;
			// Editing a server keeps the rules the user set, unless the caller passes rules of its own.
			if (entry.ToolRules is { Count: > 0 } rules)
				server["toolRules"] = new JsonObject(rules.Select(r => KeyValuePair.Create(r.Key, (JsonNode?)JsonValue.Create(r.Value))));
			else if (servers[name] is JsonObject old && old["toolRules"] is JsonObject kept)
				server["toolRules"] = kept.DeepClone();
			servers[name] = server;
		});
	}

	public void SetEnabled(string name, bool enabled) => Update(servers =>
	{
		if (servers[name] is not JsonObject server)
			return;
		if (enabled)
			server.Remove("disabled");
		else
			server["disabled"] = true;
	});

	/// <summary>Sets what happens to one tool of a server: <c>ask</c>, <c>allow</c> or <c>block</c>; null goes back to what the server says.</summary>
	public void SetToolRule(string server, string tool, string? rule) => Update(servers =>
	{
		if (servers[server] is not JsonObject entry)
			return;
		var rules = entry["toolRules"] as JsonObject ?? new JsonObject();
		if (rule is "ask" or "allow" or "block")
			rules[tool] = rule;
		else
			rules.Remove(tool);
		if (rules.Count == 0)
			entry.Remove("toolRules");
		else
			entry["toolRules"] = rules;
	});

	public bool Remove(string name)
	{
		var removed = false;
		Update(servers => removed = servers.Remove(name));
		return removed;
	}

	/// <summary>The switched-on servers as the client's <see cref="AgentClientOptions.McpServers"/>; <paramref name="oauth"/> gives the sign-in for servers that need it.</summary>
	public Dictionary<string, McpServerConfig> ToConfigs(Func<McpServerEntry, McpOAuth?>? oauth = null) =>
		List().Where(e => e.Enabled).ToDictionary(e => e.Name, e => (McpServerConfig)new McpHttpServer(e.Url, e.Headers, e.OAuth ? oauth?.Invoke(e) : null, e.ToolRules));

	/// <summary>Letters, digits, "-" and "_": the name becomes part of each tool's name (mcp__NAME__TOOL).</summary>
	public static string SafeName(string name)
	{
		var cleaned = new string([.. name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')]).Trim('-');
		if (cleaned.Length == 0)
			throw new ArgumentException("The server name needs letters or digits.");
		return cleaned.Length > 40 ? cleaned[..40] : cleaned;
	}

	void Update(Action<JsonObject> change)
	{
		lock (_gate)
		{
			var root = Read();
			if (root["mcpServers"] is not JsonObject servers)
				root["mcpServers"] = servers = new JsonObject();
			change(servers);
			Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
			File.WriteAllText(Path, root.ToJsonString(Indented));
		}
		Changed?.Invoke();
	}

	JsonObject Read()
	{
		try
		{
			return File.Exists(Path) && JsonNode.Parse(File.ReadAllText(Path)) is JsonObject root ? root : new JsonObject();
		}
		catch (JsonException)
		{
			return new JsonObject();
		}
	}

	static IEnumerable<KeyValuePair<string, JsonNode?>> Servers(JsonObject root) =>
		root["mcpServers"] is JsonObject servers ? [.. servers] : [];
}
