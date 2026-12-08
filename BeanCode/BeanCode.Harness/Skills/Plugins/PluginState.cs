using System.Text.Json.Nodes;

namespace BeanCode.Harness.Skills.Plugins;

/// <summary>
/// What the plugin screen keeps between sessions, with the keys Claude Code keeps in <c>~/.claude.json</c>: <c>favoritePlugins</c>, <c>pluginUsage</c>
/// (<c>lastUsedAt</c> in milliseconds, written when a session loads a plugin) and <c>projects[folder].disabledMcpServers</c> (<c>plugin:PLUGIN:SERVER</c>).
/// It lives in <c>~/.beancode/plugins/state.json</c>. Every change reads the file again, so two sessions do not undo each other.
/// </summary>
internal sealed class PluginState(string path)
{
	public static PluginState In(string pluginsFolder) => new(Path.Combine(pluginsFolder, "state.json"));

	JsonObject Read() => PluginJson.ReadObject(path, out _) ?? new JsonObject();

	void Write(JsonObject root)
	{
		try
		{
			PluginJson.WriteAtomic(path, root);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
	}

	public IReadOnlyList<string> Favorites() =>
		Read()["favoritePlugins"] is JsonArray list ? [.. list.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : [];

	public bool IsFavorite(string id) => Favorites().Contains(id, StringComparer.OrdinalIgnoreCase);

	public void SetFavorite(string id, bool favorite)
	{
		var root = Read();
		var list = Favorites().Where(f => !f.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
		if (favorite)
			list.Add(id);
		root["favoritePlugins"] = new JsonArray([.. list.Select(f => (JsonNode)f)]);
		Write(root);
	}

	/// <summary>When a session last loaded the plugin; null when none did.</summary>
	public DateTimeOffset? LastUsed(string id) =>
		Read()["pluginUsage"]?[id]?["lastUsedAt"] is JsonValue v && v.TryGetValue<long>(out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

	/// <summary>
	/// Gives the plugins a session loads a usage entry when they have none (as Claude Code does on install: no uses, "last used" now), so a
	/// plugin that is never used shows as not used recently two weeks later.
	/// </summary>
	public void Touch(IEnumerable<string> ids)
	{
		var list = ids.ToList();
		if (list.Count == 0)
			return;
		var root = Read();
		if (root["pluginUsage"] is not JsonObject usage)
			root["pluginUsage"] = usage = new JsonObject();
		var missing = list.Where(id => usage[id] is not JsonObject).ToList();
		if (missing.Count == 0)
			return;
		var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		foreach (var id in missing)
			usage[id] = new JsonObject { ["usageCount"] = 0, ["lastUsedAt"] = now, ["lastUsedNumStartups"] = Startups(root) };
		Write(root);
	}

	/// <summary>Records one use of a plugin (one of its skills or commands ran) now.</summary>
	public void Use(string id)
	{
		var root = Read();
		if (root["pluginUsage"] is not JsonObject usage)
			root["pluginUsage"] = usage = new JsonObject();
		var count = usage[id]?["usageCount"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
		usage[id] = new JsonObject { ["usageCount"] = count + 1, ["lastUsedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["lastUsedNumStartups"] = Startups(root) };
		Write(root);
	}

	/// <summary>Counts a session that started (Claude Code's <c>numStartups</c>).</summary>
	public void CountStartup()
	{
		var root = Read();
		root["numStartups"] = Startups(root) + 1;
		Write(root);
	}

	static int Startups(JsonObject root) => root["numStartups"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;

	/// <summary>Days and sessions since the plugin was last used; null when it has no usage entry.</summary>
	public (int Days, int Sessions)? SinceLastUse(string id)
	{
		var root = Read();
		if (root["pluginUsage"]?[id] is not JsonObject entry || entry["lastUsedAt"] is not JsonValue at || !at.TryGetValue<long>(out var ms))
			return null;
		var days = (int)Math.Max(0, Math.Floor((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ms) / 86_400_000d));
		var sessions = entry["lastUsedNumStartups"] is JsonValue s && s.TryGetValue<int>(out var then) ? Math.Max(0, Startups(root) - then) : Startups(root);
		return (days, sessions);
	}

	/// <summary>The plugin MCP servers turned off in a project, as <c>plugin:PLUGIN:SERVER</c>.</summary>
	public IReadOnlyList<string> DisabledMcpServers(string project)
	{
		foreach (var (folder, value) in Read()["projects"] as JsonObject ?? [])
			if (Paths.Same(folder, project) && value?["disabledMcpServers"] is JsonArray list)
				return [.. list.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()];
		return [];
	}

	public void SetMcpServerDisabled(string project, string name, bool disabled)
	{
		var root = Read();
		if (root["projects"] is not JsonObject projects)
			root["projects"] = projects = new JsonObject();
		var key = projects.Select(p => p.Key).FirstOrDefault(k => Paths.Same(k, project)) ?? Paths.Full(project);
		if (projects[key] is not JsonObject entry)
			projects[key] = entry = new JsonObject();
		var list = DisabledMcpServers(project).Where(n => !n.Equals(name, StringComparison.Ordinal)).ToList();
		if (disabled)
			list.Add(name);
		entry["disabledMcpServers"] = new JsonArray([.. list.Select(n => (JsonNode)n)]);
		Write(root);
	}

	/// <summary>The name a disabled plugin MCP server is kept under, as Claude Code writes it.</summary>
	public static string McpKey(string plugin, string server) => $"plugin:{plugin}:{server}";
}
