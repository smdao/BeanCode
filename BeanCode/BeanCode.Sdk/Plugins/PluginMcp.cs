using BeanCode.Harness.Skills.Plugins;
using System.Text.Json.Nodes;

namespace BeanCode.Sdk;

/// <summary>The MCP servers of the plugins that are on, as the session connects them: <c>plugin_PLUGIN_SERVER</c>, so their tools are <c>mcp__plugin_PLUGIN_SERVER__TOOL</c>.</summary>
internal static class PluginMcp
{
	/// <summary>
	/// Each plugin server: its session name, how to reach it, and the plugin. Two with one name keep the first. A server turned off in this project
	/// (<paramref name="disabled"/>, <c>plugin:PLUGIN:SERVER</c>) is left out.
	/// </summary>
	public static IReadOnlyList<(string Name, McpServerConfig Config, string PluginId)> Servers(PluginSet plugins, string projectDir, IReadOnlyCollection<string>? disabled = null)
	{
		var list = new List<(string, McpServerConfig, string)>();
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var plugin in plugins.Plugins)
			foreach (var (server, config) in plugin.Components.McpServers)
			{
				var name = $"plugin_{plugin.Name}_{server}";
				if (disabled?.Contains(PluginState.McpKey(plugin.Name, server)) == true)
					continue;
				if (!names.Add(name) || ToConfig(config, plugin, projectDir) is not { } converted)
					continue;
				list.Add((name, converted, plugin.Id));
			}
		return list;
	}

	/// <summary>One server of a plugin's <c>.mcp.json</c>, with its <c>${…}</c> filled in; null when it is neither a program nor a URL.</summary>
	static McpServerConfig? ToConfig(JsonObject config, LoadedPlugin plugin, string projectDir)
	{
		var variables = plugin.Variables(projectDir);
		string Fill(string text) => PluginVariables.Expand(text, variables);
		IReadOnlyDictionary<string, string>? Map(string key) => config[key] is JsonObject map
			? map.Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => Fill(kv.Value!.ToString()))
			: null;
		if (PluginJson.String(config, "command") is { Length: > 0 } command)
		{
			EnsureFolder(plugin.DataFolder);
			var env = new Dictionary<string, string>(Map("env") ?? new Dictionary<string, string>());
			// The server can find its plugin as Claude Code's servers do.
			foreach (var (key, value) in PluginVariables.ProgramEnvironment(variables))
				env.TryAdd(key, value);
			var args = config["args"] is JsonArray list ? list.Where(a => a is JsonValue).Select(a => Fill(a!.ToString())).ToList() : null;
			var cwd = PluginJson.String(config, "cwd") is { Length: > 0 } dir ? Path.GetFullPath(Fill(dir), projectDir) : projectDir;
			return new McpStdioServer(Fill(command), args, env, cwd);
		}
		if (PluginJson.String(config, "url") is { Length: > 0 } url)
			return new McpHttpServer(Fill(url), Map("headers"));
		return null;
	}

	static void EnsureFolder(string folder)
	{
		try
		{
			if (folder.Length > 0)
				Directory.CreateDirectory(folder);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
	}
}
