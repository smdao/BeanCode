using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;
using System.Text;

namespace BeanCode.Sdk;

/// <summary>
/// Helper agents kept as files, like the agents folder of Claude Code: <c>NAME.md</c> with <c>name:</c>, <c>description:</c> (when to use it),
/// <c>tools:</c> (separated by "|"; none means every tool the session has, except Agent) and <c>model:</c> between "---" markers, then the agent's own
/// instructions. They are read from <c>.beancode/agents</c> in the workspace, from <c>agents</c> in the workspace (the older place) and from <c>agents</c> in
/// the user's BeanCode folder (<c>~/.beancode</c>); the first of these that has a name wins. The Agent tool offers them next to the built-in types.
/// </summary>
public sealed class AgentLibrary(Workspace workspace)
{
	const string ConfigDirEnvironmentVariable = "BEANCODE_CONFIG_DIR";

	/// <summary>The tools a custom agent is usually given: what a helper needs to read, search and write. Any other built-in tool may be named too.</summary>
	public static readonly IReadOnlyList<string> AllowedTools = ["WebSearch", "WebFetch", "Glob", "Read", "Write", "Edit", "Grep", "get_datetime"];

	/// <summary>The shell tool, which a helper has only when the host turned the shell on.</summary>
	const string ShellToolName = "run_shell_command";

	/// <summary>The agents folder the workspace had before <c>.beancode/agents</c>.</summary>
	public string Folder => Path.Combine(workspace.Root, "agents");

	/// <summary>The agents of this project: <c>.beancode/agents</c> in the workspace.</summary>
	public string ProjectFolder => Path.Combine(workspace.Root, ".beancode", "agents");

	/// <summary>The agents of the user: <c>~/.beancode/agents</c>, or <c>$BEANCODE_CONFIG_DIR/agents</c> when that is set.</summary>
	public string UserFolder => Path.Combine(
		Environment.GetEnvironmentVariable(ConfigDirEnvironmentVariable) is { Length: > 0 } dir
			? dir
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beancode"),
		"agents");

	/// <summary>The folders read, the one that wins first.</summary>
	IEnumerable<string> Folders => [ProjectFolder, Folder, UserFolder];

	/// <summary>The plugins that are on: their agents are read too, named <c>PLUGIN:NAME</c>. Null: none.</summary>
	internal Func<IReadOnlyList<BeanCode.Harness.Skills.Plugins.LoadedPlugin>>? Plugins { get; set; }

	/// <summary>The plugin each plugin agent comes from, by agent name, as of the last <see cref="Load"/>.</summary>
	public IReadOnlyDictionary<string, string> PluginOrigins => _origins;

	Dictionary<string, string> _origins = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>The saved agents by name. A file that cannot be read is skipped; a name in an earlier folder hides the same name in a later one.</summary>
	public IReadOnlyDictionary<string, AgentDefinition> Load()
	{
		var agents = new Dictionary<string, AgentDefinition>(StringComparer.OrdinalIgnoreCase);
		foreach (var folder in Folders)
		{
			string[] files;
			try
			{
				if (!Directory.Exists(folder))
					continue;
				files = [.. Directory.EnumerateFiles(folder, "*.md").Order(StringComparer.Ordinal)];
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
			{
				continue;
			}
			foreach (var file in files)
			{
				try
				{
					var (name, definition) = Parse(File.ReadAllText(file), Path.GetFileNameWithoutExtension(file));
					agents.TryAdd(name.ToLowerInvariant(), definition);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
				{
				}
			}
		}
		// A plugin's agents, in Claude Code's format, named PLUGIN:NAME.
		var origins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var plugin in Plugins?.Invoke() ?? [])
			foreach (var file in plugin.Components.AgentFiles)
			{
				try
				{
					var (name, definition) = ParseClaude(File.ReadAllText(file), Path.GetFileNameWithoutExtension(file));
					var key = (plugin.Name + ":" + name).ToLowerInvariant();
					if (agents.TryAdd(key, definition))
						origins[key] = plugin.Id;
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
				{
				}
			}
		_origins = origins;
		return agents;
	}

	/// <summary>The file of a saved agent (the one <see cref="Load"/> uses), or null when there is none with that name.</summary>
	public string? PathOf(string name)
	{
		var safe = SafeName(name);
		return Folders.Select(folder => Path.Combine(folder, safe + ".md")).FirstOrDefault(File.Exists);
	}

	/// <summary>
	/// Writes a new agent file, in the project's <c>.beancode/agents</c> or, with <paramref name="scope"/> "user", in the user's agents folder.
	/// Throws <see cref="ToolArgumentException"/> when the name is taken or is one of the built-in types, or a tool is unknown.
	/// </summary>
	/// <param name="tools">The tools it may use; none (or empty) means every tool of the session except Agent.</param>
	/// <param name="scope">"project" (default) or "user".</param>
	/// <param name="model">The model it runs on; null or empty is the session's model.</param>
	public string Save(string name, string description, string instructions, IReadOnlyList<string>? tools, bool overwrite = false, string? scope = null, string? model = null)
	{
		var safe = SafeName(name);
		if (AgentTools.SubagentTypes.Contains(safe, StringComparer.OrdinalIgnoreCase))
			throw new ToolArgumentException($"'{safe}' is a built-in agent type; choose another name");
		var folder = (scope?.Trim().ToLowerInvariant()) switch
		{
			null or "" or "project" => ProjectFolder,
			"user" => UserFolder,
			_ => throw new ToolArgumentException("'scope' must be project or user"),
		};
		var path = Path.Combine(folder, safe + ".md");
		if (File.Exists(path) && !overwrite)
			throw new ToolArgumentException($"an agent named '{safe}' already exists");
		var allowed = new List<string>();
		foreach (var tool in (tools ?? []).Select(t => t.Trim()).Where(t => t.Length > 0))
		{
			var known = KnownToolName(tool) ?? throw new ToolArgumentException($"unknown tool '{tool}'; use names such as {string.Join(", ", AllowedTools)}");
			if (!allowed.Contains(known))
				allowed.Add(known);
		}
		Directory.CreateDirectory(folder);
		var text = new StringBuilder("---\n")
			.Append($"name: {safe}\n")
			.Append($"description: {description.ReplaceLineEndings(" ").Trim()}\n");
		if (allowed.Count > 0)
			text.Append($"tools: {string.Join(" | ", allowed)}\n");
		if (!string.IsNullOrWhiteSpace(model))
			text.Append($"model: {model.ReplaceLineEndings(" ").Trim()}\n");
		text.Append("---\n").Append(instructions.Trim()).Append('\n');
		File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
		return path;
	}

	/// <summary>Deletes a saved agent. False when there is none with that name.</summary>
	public bool Delete(string name)
	{
		if (PathOf(name) is not { } path)
			return false;
		File.Delete(path);
		return true;
	}

	/// <summary>The current name of a built-in tool (or the shell) in any spelling, or null when there is no such tool. Agent and SendMessage are never given to a helper, so they are unknown here.</summary>
	static string? KnownToolName(string name)
	{
		var canonical = ToolNames.Canonical(name);
		if (canonical.Equals(ShellToolName, StringComparison.OrdinalIgnoreCase))
			return ShellToolName;
		if (canonical.Equals(ToolNames.Agent, StringComparison.OrdinalIgnoreCase) || canonical.Equals(ToolNames.SendMessage, StringComparison.OrdinalIgnoreCase) || canonical.Equals(ToolNames.StartSession, StringComparison.OrdinalIgnoreCase))
			return null;
		return ToolTable.All.FirstOrDefault(d => d.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase))?.Name;
	}

	static string SafeName(string name)
	{
		var cleaned = new string([.. name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-')]).Trim('-');
		if (cleaned.Length == 0)
			throw new ToolArgumentException("the agent name needs letters or digits");
		return cleaned.Length > 40 ? cleaned[..40] : cleaned;
	}

	/// <summary>Model names of Claude Code (aliases and "inherit"): an agent that names one runs on the session's model.</summary>
	static readonly HashSet<string> ClaudeModels = new(StringComparer.OrdinalIgnoreCase) { "inherit", "sonnet", "opus", "haiku", "fable", "default" };

	/// <summary>
	/// An agent file in Claude Code's format: <c>name</c>, <c>description</c>, <c>tools</c> (separated by commas, or a YAML list) and <c>model</c> in
	/// YAML front matter. Claude's tool names become BeanCode's (<c>Bash</c> is the shell); a Claude model alias leaves the session's model.
	/// </summary>
	static (string Name, AgentDefinition Definition) ParseClaude(string text, string fallbackName)
	{
		var front = Frontmatter.Parse(text);
		var name = front.String("name") is { Length: > 0 } n ? n.Trim() : fallbackName;
		var description = front.String("description")?.Trim() ?? "";
		var tools = front.List("tools", ',', '|')?.Select(t => ToolNames.FromClaude(t.Trim())).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		var model = front.String("model")?.Trim();
		if (model is null || model.Length == 0 || ClaudeModels.Contains(model) || model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
			model = null;
		return (name, new AgentDefinition(description, front.Body.Trim(), tools is { Count: > 0 } ? tools : null, model));
	}

	static (string Name, AgentDefinition Definition) Parse(string text, string fallbackName)
	{
		var name = fallbackName;
		var description = "";
		IReadOnlyList<string>? tools = null;
		string? model = null;
		var omit = false;
		var body = text.Replace("\r", "");
		if (body.StartsWith("---\n", StringComparison.Ordinal) && body.IndexOf("\n---", 4, StringComparison.Ordinal) is var end and > 0)
		{
			foreach (var line in body[4..end].Split('\n'))
			{
				var colon = line.IndexOf(':');
				if (colon <= 0)
					continue;
				var key = line[..colon].Trim();
				var value = line[(colon + 1)..].Trim();
				if (key == "name" && value.Length > 0)
					name = value;
				else if (key == "description")
					description = value;
				else if (key == "tools" && value.Length > 0)
					tools = [.. value.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
				else if (key == "model" && value.Length > 0)
					model = value;
				else if (key == "omitBeancodeMd")
					omit = value.Equals("true", StringComparison.OrdinalIgnoreCase);
			}
			body = body[(end + 4)..];
		}
		return (name, new AgentDefinition(description, body.Trim(), tools, model, omit));
	}
}
