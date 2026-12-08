using BeanCode.Harness.Skills.Plugins;
using System.Text;

namespace BeanCode.Sdk;

/// <summary>
/// <c>/plugin</c>: the plugins and marketplaces of this session, and the same commands as <c>beancode plugin</c> (install, uninstall, enable, disable,
/// update, details, marketplace add/list/remove/update). A change applies to the next session, or after <c>/reload-plugins</c>.
/// </summary>
internal static class PluginCommands
{
	const string Usage = "/plugin [list | install NAME@MARKETPLACE [--scope user|project|local] | uninstall ID | enable ID | disable ID | update ID | details ID | marketplace add SOURCE | marketplace list | marketplace remove NAME | marketplace update [NAME]]";

	public static SlashCommand Create(AgentClient c) =>
		SlashCommand.TextAsync("plugin", "Manage BeanCode plugins", ctx => RunAsync(c, ctx), Usage, ["plugins"]);

	static async Task<string> RunAsync(AgentClient c, CommandContext ctx)
	{
		if (c._options.Plugins is not { Folder: { } folder } options)
			return "Plugins are not set up in this app.";
		var words = BuiltInCommands.SplitCommandLine(ctx.Args);
		PluginScope? scope = null;
		var yes = false;
		var keepData = false;
		var rest = new List<string>();
		for (var i = 0; i < words.Count; i++)
		{
			switch (words[i])
			{
				case "--scope" or "-s" when i + 1 < words.Count:
					scope = words[++i].ToLowerInvariant() switch
					{
						"user" => PluginScope.User,
						"project" => PluginScope.Project,
						"local" => PluginScope.Local,
						_ => null,
					};
					if (scope is null)
						return "--scope must be user, project or local.";
					break;
				case "-y" or "--yes":
					yes = true;
					break;
				case "--keep-data":
					keepData = true;
					break;
				default:
					rest.Add(words[i]);
					break;
			}
		}
		var manager = new PluginManager(folder, options.UserSettingsPath ?? BeanCodeSettings.DefaultPath, c.Workspace.Root);
		string Arg(int index, string what) => rest.Count > index ? rest[index] : throw new PluginException($"Usage: /plugin {string.Join(' ', rest)} {what}");
		try
		{
			switch (rest.Count == 0 ? "" : rest[0].ToLowerInvariant())
			{
				case "" or "list":
					return Overview(c, manager);
				case "install" or "i":
				{
					var installed = await manager.InstallAsync(Arg(1, "NAME@MARKETPLACE"), scope ?? PluginScope.User, (risks, ct) => ConfirmAsync(c, Arg(1, ""), risks, yes, ct), ctx.Cancellation).ConfigureAwait(false);
					return $"Installed {installed.Id} {installed.Version} (scope: {Name(installed.Scope)}). Type /reload-plugins to use it now.";
				}
				case "uninstall" or "remove":
				{
					var id = Arg(1, "ID");
					var gone = manager.Uninstall(id, scope ?? PluginScope.User, keepData);
					return $"Uninstalled {id} (scope: {Name(scope ?? PluginScope.User)}).{(gone ? "" : " It is still installed in another scope.")} Type /reload-plugins to apply it now.";
				}
				case "enable" or "disable":
				{
					var on = rest[0].Equals("enable", StringComparison.OrdinalIgnoreCase);
					if (!on && rest.Count > 1 && rest[1] is "-a" or "--all")
						return $"Turned off {manager.DisableAll(scope).Count} plugin(s). Type /reload-plugins to apply it now.";
					var id = Arg(1, "ID");
					var written = manager.SetEnabled(id, on, scope);
					return $"{(on ? "Turned on" : "Turned off")} {id} (scope: {Name(written)}). Type /reload-plugins to apply it now.";
				}
				case "update":
				{
					var id = Arg(1, "ID");
					var updated = await manager.UpdateAsync(id, scope, ctx.Cancellation).ConfigureAwait(false);
					return updated is null ? $"{id} is up to date." : $"Updated {id} to {updated.Version}. Type /reload-plugins to use it now.";
				}
				case "details":
				{
					var d = manager.Details(Arg(1, "ID"));
					var text = new StringBuilder($"{d.Name}{(d.Version is { } version ? " " + version : "")}\n{d.Path}");
					text.Append($"\nSkills: {Join(d.Skills)}\nAgents: {Join(d.Agents)}\nHooks: {Join(d.Hooks)}\nMCP servers: {Join(d.McpServers)}");
					if (d.Ignored.Count > 0)
						text.Append("\nNot run by BeanCode: ").Append(string.Join("; ", d.Ignored));
					if (d.Warnings.Count > 0)
						text.Append("\nProblems: ").Append(string.Join("; ", d.Warnings));
					return text.ToString();
				}
				case "marketplace" or "marketplaces":
					switch (rest.Count > 1 ? rest[1].ToLowerInvariant() : "list")
					{
						case "add":
						{
							var added = await manager.AddMarketplaceAsync(Arg(2, "SOURCE"), scope ?? PluginScope.User, null, ctx.Cancellation).ConfigureAwait(false);
							return $"Added marketplace {added.Name} ({added.Plugins.Count} plugin(s)). Install one with /plugin install NAME@{added.Name}.";
						}
						case "list":
							return Marketplaces(manager);
						case "remove" or "rm":
						{
							var name = Arg(2, "NAME");
							var removed = manager.RemoveMarketplace(name, scope);
							return $"Removed marketplace {name}." + (removed.Count == 0 ? "" : $" Also uninstalled {removed.Count} plugin(s): {string.Join(", ", removed)}.");
						}
						case "update":
						{
							var results = await manager.UpdateMarketplacesAsync(rest.Count > 2 ? rest[2] : null, ctx.Cancellation).ConfigureAwait(false);
							return string.Join('\n', results.Select(r => r.Error is null ? $"Updated marketplace {r.Name}." : $"{r.Name}: {r.Error}"));
						}
						default:
							return "Usage: /plugin marketplace add SOURCE | list | remove NAME | update [NAME]";
					}
				default:
					return "Usage: " + Usage;
			}
		}
		catch (Exception e) when (e is PluginException or InvalidOperationException or IOException or UnauthorizedAccessException)
		{
			return e.Message;
		}
	}

	/// <summary>Before a plugin that runs commands is installed, the person is asked (they see what it runs). With nobody to ask, -y is needed.</summary>
	static async Task<bool> ConfirmAsync(AgentClient c, string plugin, IReadOnlyList<PluginRisk> risks, bool yes, CancellationToken ct)
	{
		if (yes)
			return true;
		var question = new StringBuilder($"{plugin} runs these commands on this machine, without asking each time:");
		foreach (var risk in risks)
			question.Append($"\n  {(risk.Kind == "hook" ? "hook" : "MCP server")} {risk.Name}: {risk.Command}");
		question.Append("\nInstall it?");
		if (c._options.OnAskUser is not { } ask)
			throw new PluginException(question.ToString().Replace("\nInstall it?", "\nAdd -y to install it.", StringComparison.Ordinal));
		var answer = await ask(question.ToString(), ["Install", "Cancel"], ct).ConfigureAwait(false);
		return answer is not null && answer.Trim().StartsWith("Install", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>What <c>/plugin</c> shows: the plugins that are on in this session, the installed ones, the marketplaces, and why some are not loaded.</summary>
	static string Overview(AgentClient c, PluginManager manager)
	{
		var text = new StringBuilder();
		var on = c.PluginSet;
		if (on.Plugins.Count == 0)
			text.Append("No plugins are on in this session.");
		else
		{
			text.Append($"{on.Plugins.Count} plugin(s) on in this session:");
			foreach (var p in on.Plugins)
			{
				var parts = new List<string>();
				var skills = c.Skills.List().Count(s => s.PluginId == p.Id);
				if (skills > 0)
					parts.Add($"{skills} skill(s)");
				if (p.Components.AgentFiles.Count > 0)
					parts.Add($"{p.Components.AgentFiles.Count} agent(s)");
				if (p.Components.Hooks.Count > 0)
					parts.Add($"{p.Components.Hooks.Count} hook(s)");
				if (p.Components.McpServers.Count > 0)
					parts.Add($"{p.Components.McpServers.Count} MCP server(s)");
				text.Append($"\n  {p.Id}{(p.Version is { } v ? " " + v : "")} ({p.Scope}){(parts.Count > 0 ? " — " + string.Join(", ", parts) : "")}");
				if (p.Components.Ignored.Count > 0)
					text.Append($"\n    not run by BeanCode: {string.Join("; ", p.Components.Ignored)}");
			}
		}
		var installed = manager.List();
		var off = installed.Where(i => !on.Plugins.Any(p => p.Id.Equals(i.Id, StringComparison.OrdinalIgnoreCase))).ToList();
		if (off.Count > 0)
		{
			text.Append("\nInstalled but not on in this session:");
			foreach (var i in off)
				text.Append($"\n  {i.Id} {i.Version} (scope {Name(i.Scope)}, {(i.Enabled ? "on — /reload-plugins" : "off")})");
		}
		foreach (var note in on.Notes)
			text.Append("\nNote: ").Append(note);
		foreach (var warning in on.Warnings)
			text.Append("\nWarning: ").Append(warning);
		text.Append('\n').Append(Marketplaces(manager));
		text.Append("\nCommands: ").Append(Usage);
		return text.ToString();
	}

	static string Marketplaces(PluginManager manager)
	{
		var list = manager.ListMarketplaces();
		if (list.Count == 0)
			return "No marketplaces. Add one with /plugin marketplace add SOURCE (for example anthropics/claude-plugins-official).";
		var text = new StringBuilder($"{list.Count} marketplace(s):");
		foreach (var m in list)
			text.Append($"\n  {m.Name} — {m.Kind} {m.Source}, {m.Plugins.Count} plugin(s){(m.Error is { } e ? $" (error: {e})" : "")}");
		return text.ToString();
	}

	static string Join(IReadOnlyList<string> items) => items.Count == 0 ? "none" : string.Join(", ", items);

	static string Name(PluginScope scope) => Scopes.Name(scope);
}
