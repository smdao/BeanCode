using BeanCode.Sdk;

namespace BeanCode.Harness.Skills.Plugins;

/// <summary>A plugin that is on for this session, with what it brings.</summary>
/// <param name="Id"><c>NAME@MARKETPLACE</c>, or <c>NAME@inline</c> for one loaded with <c>--plugin-dir</c>.</param>
/// <param name="Root">Its folder (<c>${CLAUDE_PLUGIN_ROOT}</c>).</param>
/// <param name="DataFolder">Its data folder (<c>${CLAUDE_PLUGIN_DATA}</c>), made when a part of the plugin starts.</param>
/// <param name="Scope"><c>user</c>, <c>project</c>, <c>local</c> or <c>inline</c>.</param>
internal sealed record LoadedPlugin(string Id, string Name, string Marketplace, string Root, string DataFolder, string? Version, string Scope, PluginManifest Manifest, PluginComponents Components)
{
	/// <summary>The values of the <c>${…}</c> variables for this plugin; <c>CLAUDE_</c> and <c>BEANCODE_</c> spellings are both filled in by the callers.</summary>
	public IReadOnlyDictionary<string, string> Variables(string projectDir) => new Dictionary<string, string>(StringComparer.Ordinal)
	{
		["PLUGIN_ROOT"] = Root,
		["PLUGIN_DATA"] = DataFolder,
		["PROJECT_DIR"] = projectDir,
	};
}

/// <summary>The plugins of a session, what could not be loaded and why, and notes for <c>/plugin</c>.</summary>
internal sealed record PluginSet(IReadOnlyList<LoadedPlugin> Plugins, IReadOnlyList<string> Warnings, IReadOnlyList<string> Notes)
{
	public static PluginSet Empty { get; } = new([], [], []);
}

/// <summary>What to load: the plugins folder, the settings, the project and whether its scopes count, and the folders of <c>--plugin-dir</c>.</summary>
/// <param name="ProjectScopes">True in a folder the person trusts: the project and local scopes count.</param>
/// <param name="InstalledOff">True (<c>BEANCODE_DISABLE_PLUGINS=1</c>): only the <paramref name="PluginDirs"/> plugins are loaded.</param>
internal sealed record PluginLoadRequest(string PluginsFolder, string UserSettings, string? ProjectRoot, bool ProjectScopes, IReadOnlyList<string> PluginDirs, bool InstalledOff = false);

/// <summary>Finds the plugins that are on for a session, as Claude Code decides it.</summary>
internal static class PluginLoader
{
	/// <summary>
	/// The plugins from <c>--plugin-dir</c> first, then each installed plugin (in the order of <c>installed_plugins.json</c>) that has an
	/// installation for this session (the person's, or the project's or local one of this project in a trusted folder) and is on: the
	/// <c>enabledPlugins</c> value of the local, else the project, else the person's settings, else the plugin's <c>defaultEnabled</c>.
	/// A plugin that cannot be read is left out with a warning; the others still load.
	/// </summary>
	public static PluginSet Load(PluginLoadRequest request)
	{
		var plugins = new List<LoadedPlugin>();
		var warnings = new List<string>();
		var notes = new List<string>();
		var layout = new PluginLayout(request.PluginsFolder);

		foreach (var dir in request.PluginDirs)
			foreach (var root in InlineRoots(dir, warnings))
				if (Read(root, null, "inline", layout, warnings) is { } plugin)
					plugins.Add(plugin);

		if (!request.InstalledOff)
		{
			var settings = new PluginSettings(request.UserSettings, request.ProjectRoot);
			var user = settings.Enabled(PluginScope.User);
			var project = request.ProjectScopes ? settings.Enabled(PluginScope.Project) : new Dictionary<string, bool>();
			var local = request.ProjectScopes ? settings.Enabled(PluginScope.Local) : new Dictionary<string, bool>();
			var installed = InstalledPlugins.Read(layout.InstalledPluginsFile);
			foreach (var (id, entries) in installed.Plugins)
			{
				var applying = entries.Where(e => e.AppliesTo(request.ProjectRoot)).ToList();
				if (!request.ProjectScopes && applying.Any(e => e.Scope != PluginScope.User))
				{
					if (applying.All(e => e.Scope != PluginScope.User))
						notes.Add($"{id} is installed for this project but not loaded: the folder is not trusted.");
					applying.RemoveAll(e => e.Scope != PluginScope.User);
				}
				if (applying.Count == 0)
					continue;
				// The most specific installation gives the folder: local, then project, then the person's.
				var entry = applying.OrderByDescending(e => e.Scope).First();
				var marketplace = id.Contains('@') ? id[(id.LastIndexOf('@') + 1)..] : "";
				if (!Directory.Exists(entry.InstallPath))
				{
					warnings.Add($"{id}: its folder {entry.InstallPath} is missing; install it again.");
					continue;
				}
				var manifest = PluginManifest.Read(entry.InstallPath, out var error);
				if (manifest is null)
				{
					warnings.Add($"{id} was not loaded: {error}");
					continue;
				}
				bool? on = local.TryGetValue(id, out var l) ? l : project.TryGetValue(id, out var p) ? p : user.TryGetValue(id, out var u) ? u : null;
				if (!(on ?? manifest.DefaultEnabled))
					continue;
				if (Read(entry.InstallPath, marketplace, Scopes.Name(entry.Scope), layout, warnings, manifest, id, entry.Version) is { } plugin)
					plugins.Add(plugin);
			}
			// A plugin the settings turn on that is not installed here: Claude Code offers to install it; BeanCode says how.
			foreach (var (id, value) in user.Concat(project).Concat(local))
				if (value && installed.EntriesOf(id).Count == 0 && !notes.Any(n => n.StartsWith(id + " ", StringComparison.Ordinal)))
					notes.Add($"{id} is turned on in the settings but not installed: run beancode plugin install {id}");
		}

		// Two plugins with one name (from two marketplaces) both load; their parts with one name keep the first, as in Claude Code, but here it is said.
		foreach (var group in plugins.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
			warnings.Add($"{group.Count()} plugins are named \"{group.Key}\" ({string.Join(", ", group.Select(p => p.Id))}): where their parts have the same name, {group.First().Id} is used.");
		return new PluginSet(plugins, warnings, notes);
	}

	/// <summary>The plugin folders of a <c>--plugin-dir</c> value: the folder itself when it is a plugin, else each of its subfolders that is one.</summary>
	static IEnumerable<string> InlineRoots(string dir, List<string> warnings)
	{
		var full = Path.GetFullPath(dir);
		if (!Directory.Exists(full))
		{
			warnings.Add($"--plugin-dir {dir}: no such folder");
			yield break;
		}
		if (LooksLikePlugin(full))
		{
			yield return full;
			yield break;
		}
		var any = false;
		foreach (var child in Directory.EnumerateDirectories(full).Order(StringComparer.Ordinal))
			if (!Path.GetFileName(child).StartsWith('.') && LooksLikePlugin(child))
			{
				any = true;
				yield return child;
			}
		if (!any)
			warnings.Add($"--plugin-dir {dir}: neither the folder nor a folder in it is a plugin (no {PluginManifest.Folder}/{PluginManifest.FileName}).");
	}

	static bool LooksLikePlugin(string folder) =>
		File.Exists(PluginManifest.PathIn(folder)) || new[] { "skills", "commands", "agents" }.Any(d => Directory.Exists(Path.Combine(folder, d)))
		|| File.Exists(Path.Combine(folder, "hooks", "hooks.json")) || File.Exists(Path.Combine(folder, ".mcp.json"));

	/// <summary>Reads one plugin folder; null (with a warning) when its manifest cannot be read.</summary>
	static LoadedPlugin? Read(string root, string? marketplace, string scope, PluginLayout layout, List<string> warnings, PluginManifest? manifest = null, string? id = null, string? version = null)
	{
		if (manifest is null)
		{
			manifest = PluginManifest.Read(root, out var error);
			if (manifest is null)
			{
				warnings.Add($"The plugin in {root} was not loaded: {error}");
				return null;
			}
		}
		id ??= manifest.Name + "@" + (marketplace ?? "inline");
		PluginComponents components;
		try
		{
			components = PluginComponents.Scan(root, manifest);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			warnings.Add($"{id} was not loaded: {e.Message}");
			return null;
		}
		foreach (var warning in components.Warnings)
			warnings.Add($"{id}: {warning}");
		// A --plugin-dir plugin is not installed, so nothing of it goes into the plugins folder: its data folder is a temporary one.
		var data = marketplace is null ? Path.Combine(Path.GetTempPath(), "beancode-plugins", "data", PluginLayout.Segment(id)) : layout.DataFor(id);
		return new LoadedPlugin(id, manifest.Name, marketplace ?? "inline", root, data, manifest.Version ?? version, scope, manifest, components);
	}
}
