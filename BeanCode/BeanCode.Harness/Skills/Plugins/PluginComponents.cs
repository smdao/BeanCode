using System.Text.Json.Nodes;

namespace BeanCode.Harness.Skills.Plugins;

/// <summary>A command hook of a plugin, as <c>hooks.json</c> declares it: <c>{"type": "command", "command": …, "args"?: […], "timeout"?: seconds}</c>.</summary>
/// <param name="Event">The event, for example <c>PreToolUse</c>.</param>
/// <param name="Matcher">The matcher of its group (a tool name pattern); null matches everything.</param>
/// <param name="Command">The command line, or with <paramref name="Args"/> the program to run.</param>
/// <param name="Args">The exec form: the arguments, each passed as it is (no shell).</param>
/// <param name="TimeoutSeconds">How long it may run; 60 when not given.</param>
internal sealed record PluginHookCommand(string Event, string? Matcher, string Command, IReadOnlyList<string>? Args, int TimeoutSeconds);

/// <summary>
/// What a plugin folder brings, found the way Claude Code finds it: the folders <c>skills/</c>, <c>commands/</c>, <c>agents/</c>,
/// <c>hooks/hooks.json</c> and <c>.mcp.json</c>, plus the paths its <c>plugin.json</c> adds. What BeanCode does not run is listed in
/// <see cref="Ignored"/>; what is wrong, in <see cref="Warnings"/>.
/// </summary>
internal sealed class PluginComponents
{
	/// <summary>The hook events BeanCode runs.</summary>
	public static readonly IReadOnlyList<string> SupportedEvents = ["PreToolUse", "PostToolUse", "PostToolUseFailure", "UserPromptSubmit", "SubagentStart", "SubagentStop", "SessionStart", "Stop"];

	/// <summary>Folders that hold skill folders (<c>NAME/SKILL.md</c>).</summary>
	public List<string> SkillFolders { get; } = [];

	/// <summary>Skill folders named one by one in <c>plugin.json</c>.</summary>
	public List<string> SingleSkills { get; } = [];

	/// <summary>Folders of command files (<c>*.md</c>, read with their subfolders).</summary>
	public List<string> CommandFolders { get; } = [];

	/// <summary>Command files named one by one in <c>plugin.json</c>.</summary>
	public List<string> CommandFiles { get; } = [];

	/// <summary>Agent files (<c>*.md</c>).</summary>
	public List<string> AgentFiles { get; } = [];

	/// <summary>The command hooks BeanCode runs.</summary>
	public List<PluginHookCommand> Hooks { get; } = [];

	/// <summary>The names of its language servers (<c>lspServers</c>, <c>.lsp.json</c>). BeanCode does not run them; the plugin screen lists them as Claude Code does.</summary>
	public List<string> LspServers { get; } = [];

	/// <summary><c>author</c> of <c>plugin.json</c> (its <c>name</c> when it is an object); null when there is none.</summary>
	public string? Author { get; private set; }

	/// <summary><c>homepage</c> of <c>plugin.json</c>; null when there is none.</summary>
	public string? Homepage { get; private set; }

	/// <summary>The MCP servers, by their name in the plugin, as written (<c>command</c>/<c>args</c>/<c>env</c>, or <c>type</c>/<c>url</c>/<c>headers</c>).</summary>
	public List<(string Name, JsonObject Config)> McpServers { get; } = [];

	/// <summary>Parts of the plugin BeanCode does not run, each with what it is.</summary>
	public List<string> Ignored { get; } = [];

	/// <summary>Problems: a path outside the plugin, a file that cannot be read.</summary>
	public List<string> Warnings { get; } = [];

	/// <summary>Finds what the plugin in <paramref name="root"/> brings.</summary>
	public static PluginComponents Scan(string root, PluginManifest manifest)
	{
		var found = new PluginComponents();
		var raw = manifest.Raw;
		var seen = new HashSet<string>(StringComparer.Ordinal);
		bool First(string path) => seen.Add(Paths.Normal(path));

		// Skills: skills/ and the paths of "skills".
		if (Directory.Exists(Path.Combine(root, "skills")) && First(Path.Combine(root, "skills")))
			found.SkillFolders.Add(Path.Combine(root, "skills"));
		foreach (var path in found.PathsOf(root, raw, "skills"))
		{
			if (!Directory.Exists(path) || !First(path))
				continue;
			if (Directory.EnumerateFiles(path, "*.md").Any(f => Path.GetFileName(f).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)))
				found.SingleSkills.Add(path);
			else
				found.SkillFolders.Add(path);
		}

		// Commands: commands/ and the paths of "commands".
		if (Directory.Exists(Path.Combine(root, "commands")) && First(Path.Combine(root, "commands")))
			found.CommandFolders.Add(Path.Combine(root, "commands"));
		foreach (var path in found.PathsOf(root, raw, "commands"))
		{
			if (File.Exists(path) && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && First(path))
				found.CommandFiles.Add(path);
			else if (Directory.Exists(path) && First(path))
				found.CommandFolders.Add(path);
		}

		// Agents: agents/*.md and the paths of "agents".
		var agentFolders = new List<string> { Path.Combine(root, "agents") };
		foreach (var path in found.PathsOf(root, raw, "agents"))
		{
			if (File.Exists(path) && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
			{
				if (First(path))
					found.AgentFiles.Add(path);
			}
			else
				agentFolders.Add(path);
		}
		foreach (var folder in agentFolders.Where(Directory.Exists))
			foreach (var file in SafeFiles(folder, "*.md"))
				if (First(file))
					found.AgentFiles.Add(file);

		// Hooks: hooks/hooks.json and "hooks" (a path, a list of paths, or the hooks themselves).
		var hookFiles = new List<string>();
		var defaultHooks = Path.Combine(root, "hooks", "hooks.json");
		if (File.Exists(defaultHooks))
			hookFiles.Add(defaultHooks);
		if (raw["hooks"] is JsonObject inlineHooks)
			found.ReadHooks(inlineHooks["hooks"] as JsonObject ?? inlineHooks, "plugin.json");
		else
			foreach (var path in found.PathsOf(root, raw, "hooks"))
			{
				if (!File.Exists(path))
					found.Warnings.Add($"hooks file not found: {path} (plugin.json names it)");
				else
					hookFiles.Add(path);
			}
		if (raw["hooks"] is JsonArray hookItems)
			foreach (var item in hookItems.OfType<JsonObject>())
				found.ReadHooks(item["hooks"] as JsonObject ?? item, "plugin.json");
		foreach (var file in hookFiles.Where(First))
		{
			var hooks = PluginJson.ReadObject(file, out var error);
			if (error is not null)
				found.Warnings.Add($"{file} is not valid JSON: {error}");
			else if (hooks?["hooks"] is JsonObject events)
				found.ReadHooks(events, Path.GetRelativePath(root, file));
			else if (hooks?["modules"] is not null)
				found.Ignored.Add($"hooks modules in {Path.GetRelativePath(root, file)} (JavaScript hook modules are not supported)");
		}

		// MCP servers: .mcp.json and "mcpServers" (a path, a list, or the servers themselves).
		var mcpFiles = new List<string>();
		if (File.Exists(Path.Combine(root, ".mcp.json")))
			mcpFiles.Add(Path.Combine(root, ".mcp.json"));
		if (raw["mcpServers"] is JsonObject inlineServers)
			found.ReadServers(inlineServers["mcpServers"] as JsonObject ?? inlineServers);
		else
			foreach (var path in found.PathsOf(root, raw, "mcpServers"))
			{
				if (path.EndsWith(".mcpb", StringComparison.OrdinalIgnoreCase))
					found.Ignored.Add($"MCP bundle {Path.GetRelativePath(root, path)} (.mcpb bundles are not supported)");
				else if (File.Exists(path))
					mcpFiles.Add(path);
				else
					found.Warnings.Add($"MCP servers file not found: {path} (plugin.json names it)");
			}
		if (raw["mcpServers"] is JsonArray serverItems)
			foreach (var item in serverItems.OfType<JsonObject>())
				found.ReadServers(item["mcpServers"] as JsonObject ?? item);
		foreach (var file in mcpFiles.Where(First))
		{
			var servers = PluginJson.ReadObject(file, out var error);
			if (error is not null)
				found.Warnings.Add($"{file} is not valid JSON: {error}");
			else if (servers is not null)
				found.ReadServers(servers["mcpServers"] as JsonObject ?? servers);
		}

		// Paths plugin.json names that are not there, reported as Claude Code reports them.
		foreach (var (key, label) in new[] { ("commands", "commands"), ("agents", "agents"), ("skills", "skills"), ("outputStyles", "output-styles") })
			foreach (var missing in MissingPaths(root, raw, key))
				found.Warnings.Add($"{label} path not found: {missing}");

		// Language servers: listed, not run.
		if (raw["lspServers"] is JsonObject lsp)
			found.LspServers.AddRange(lsp.Select(kv => kv.Key));
		else if (PluginJson.String(raw, "lspServers") is { Length: > 0 } lspFile && PluginJson.ReadObject(Path.Combine(root, lspFile), out _) is { } fromFile)
			found.LspServers.AddRange(fromFile.Select(kv => kv.Key));
		if (PluginJson.ReadObject(Path.Combine(root, ".lsp.json"), out _) is { } lspJson)
			found.LspServers.AddRange(lspJson.Select(kv => kv.Key).Where(k => !found.LspServers.Contains(k)));

		found.Author = raw["author"] switch
		{
			JsonObject author => PluginJson.String(author, "name"),
			JsonValue value when value.TryGetValue<string>(out var text) => text,
			_ => null,
		};
		found.Homepage = PluginJson.String(raw, "homepage");

		// What BeanCode does not run.
		foreach (var (key, what) in new[] { ("lspServers", "language servers (lspServers)"), ("outputStyles", "output styles (outputStyles)"), ("themes", "themes"),
			("monitors", "monitors"), ("userConfig", "user options (userConfig); ${user_config.*} is left as written"), ("channels", "channels") })
			if (raw.ContainsKey(key))
				found.Ignored.Add(what);
		foreach (var (path, what) in new[] { (".lsp.json", "language servers (.lsp.json)"), ("output-styles", "output styles (output-styles/)"), ("themes", "themes (themes/)"),
			("monitors", "monitors (monitors/)") })
			if ((File.Exists(Path.Combine(root, path)) || Directory.Exists(Path.Combine(root, path))) && !found.Ignored.Any(i => i.StartsWith(what.Split(' ')[0], StringComparison.Ordinal)))
				found.Ignored.Add(what);
		return found;
	}

	/// <summary>The paths a key of <c>plugin.json</c> names (a string or a list of strings), each inside the plugin; one that leaves it is a warning.</summary>
	List<string> PathsOf(string root, JsonObject raw, string key)
	{
		var values = raw[key] switch
		{
			JsonValue v when v.TryGetValue<string>(out var s) => [s],
			JsonArray a => a.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList(),
			_ => new List<string>(),
		};
		var paths = new List<string>();
		foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)))
		{
			var full = Path.GetFullPath(Path.Combine(root, value.Trim()));
			if (!Paths.Inside(full, root))
			{
				Warnings.Add($"\"{key}\" names {value}, which is outside the plugin; it was left out");
				continue;
			}
			paths.Add(full);
		}
		return paths;
	}

	/// <summary>The paths a key of <c>plugin.json</c> names, inside the plugin, that do not exist.</summary>
	static IEnumerable<string> MissingPaths(string root, JsonObject raw, string key)
	{
		var values = raw[key] switch
		{
			JsonValue v when v.TryGetValue<string>(out var s) => [s],
			JsonArray a => a.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList(),
			_ => new List<string>(),
		};
		foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)))
		{
			var full = Path.GetFullPath(Path.Combine(root, value.Trim()));
			if (Paths.Inside(full, root) && !File.Exists(full) && !Directory.Exists(full))
				yield return full;
		}
	}

	/// <summary>The names of the skills (<c>skills/NAME/SKILL.md</c>) and the commands (<c>commands/NAME.md</c>, <c>SUB:NAME</c> in a subfolder), without the plugin's prefix.</summary>
	public (List<string> Skills, List<string> Commands) Names()
	{
		var skills = new List<string>();
		var commands = new List<string>();
		static bool HasSkill(string dir) => Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.md").Any(f => Path.GetFileName(f).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase));
		try
		{
			foreach (var folder in SkillFolders.Where(Directory.Exists))
				foreach (var dir in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
					if (!Path.GetFileName(dir).StartsWith('.') && HasSkill(dir))
						skills.Add(Path.GetFileName(dir));
			skills.AddRange(SingleSkills.Where(HasSkill).Select(d => Path.GetFileName(Path.TrimEndingDirectorySeparator(d))));
			foreach (var folder in CommandFolders.Where(Directory.Exists))
				foreach (var file in Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
				{
					var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
					if (relative.Split('/').Any(part => part.StartsWith('.')))
						continue;
					var isSkill = Path.GetFileName(file).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);
					var name = isSkill ? Path.GetDirectoryName(relative)?.Replace('/', ':') ?? "" : relative[..^3].Replace('/', ':');
					if (name.Length > 0)
						(isSkill ? skills : commands).Add(name);
				}
			commands.AddRange(CommandFiles.Where(File.Exists).Select(Path.GetFileNameWithoutExtension).OfType<string>());
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
		return (skills, commands);
	}

	void ReadHooks(JsonObject events, string where)
	{
		foreach (var (name, value) in events)
		{
			if (value is not JsonArray groups)
				continue;
			var supported = SupportedEvents.Contains(name);
			foreach (var group in groups.OfType<JsonObject>())
			{
				var matcher = PluginJson.String(group, "matcher") is { Length: > 0 } m ? m : null;
				foreach (var hook in (group["hooks"] as JsonArray ?? []).OfType<JsonObject>())
				{
					var type = PluginJson.String(hook, "type") ?? "command";
					if (!supported)
					{
						Ignored.Add($"{name} hook in {where} (the event is not supported)");
						continue;
					}
					if (type != "command")
					{
						Ignored.Add($"{name} hook of type \"{type}\" in {where} (only \"command\" hooks are supported)");
						continue;
					}
					if (PluginJson.String(hook, "command") is not { Length: > 0 } command)
					{
						Warnings.Add($"a {name} hook in {where} has no command");
						continue;
					}
					IReadOnlyList<string>? args = hook["args"] is JsonArray list ? [.. list.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s : x.ToJsonString())] : null;
					var timeout = hook["timeout"] is JsonValue t && t.TryGetValue<double>(out var seconds) && seconds > 0 ? (int)Math.Ceiling(seconds) : 60;
					Hooks.Add(new PluginHookCommand(name, matcher, command, args, timeout));
				}
			}
		}
	}

	void ReadServers(JsonObject servers)
	{
		foreach (var (name, value) in servers)
		{
			if (value is not JsonObject config)
				continue;
			var type = PluginJson.String(config, "type")?.Trim().ToLowerInvariant();
			if (PluginJson.String(config, "command") is { Length: > 0 } && type is null or "stdio"
				|| type is "http" or "sse" or "streamable-http" && PluginJson.String(config, "url") is { Length: > 0 }
				|| type is null && PluginJson.String(config, "url") is { Length: > 0 })
			{
				if (McpServers.Any(s => s.Name.Equals(name, StringComparison.Ordinal)))
					continue;
				McpServers.Add((name, (JsonObject)config.DeepClone()));
			}
			else
				Ignored.Add($"MCP server {name} (type \"{type ?? "unknown"}\" is not supported)");
		}
	}

	static IEnumerable<string> SafeFiles(string folder, string pattern)
	{
		try
		{
			return [.. Directory.EnumerateFiles(folder, pattern).Where(f => !Path.GetFileName(f).StartsWith('.')).Order(StringComparer.Ordinal)];
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return [];
		}
	}

	/// <summary>How many command hooks of each event, as <c>details</c> shows them.</summary>
	public IEnumerable<(string Event, int Count)> HookCounts() => Hooks.GroupBy(h => h.Event).Select(g => (g.Key, g.Count()));
}
