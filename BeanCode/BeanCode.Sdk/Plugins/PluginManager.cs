using BeanCode.Harness.Skills.Plugins;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BeanCode.Sdk;

/// <summary>
/// Adds marketplaces and installs plugins the way Claude Code does, in BeanCode's own folders: <c>known_marketplaces.json</c>,
/// <c>installed_plugins.json</c>, <c>marketplaces/</c>, <c>cache/</c> and <c>data/</c> in the plugins folder, and the <c>enabledPlugins</c> and
/// <c>extraKnownMarketplaces</c> of the settings file of each scope. A marketplace's <c>marketplace.json</c> and a plugin's <c>plugin.json</c>
/// are only read. Fetching uses the machine's <c>git</c>, so this works on computers, not on phones. A change takes effect in the next session,
/// or after <c>/reload-plugins</c>.
/// </summary>
/// <param name="pluginsFolder">The plugins folder, normally <c>~/.beancode/plugins</c>.</param>
/// <param name="userSettingsPath">The person's settings file, normally <c>~/.beancode/settings.json</c>.</param>
/// <param name="projectRoot">The project whose <c>.beancode/settings.json</c> and <c>.beancode/settings.local.json</c> are the project and local scopes; null when there is none.</param>
public sealed class PluginManager(string pluginsFolder, string userSettingsPath, string? projectRoot)
{
	readonly PluginLayout _layout = new(Path.GetFullPath(pluginsFolder));
	readonly PluginSettings _settings = new(userSettingsPath, projectRoot is null ? null : Paths.Full(projectRoot));
	string? Project => _settings.ProjectRoot;

	/// <summary>The plugins folder.</summary>
	public string Folder => _layout.Root;

	// ---- marketplaces ----

	/// <summary>
	/// Adds a marketplace: <c>owner/repo</c> (GitHub), a git URL, an https URL of a <c>marketplace.json</c>, or a folder. Its name is the <c>name</c>
	/// of its <c>marketplace.json</c>. It is recorded in <c>known_marketplaces.json</c> and declared in the settings of <paramref name="scope"/>.
	/// </summary>
	/// <param name="sparse">For a monorepo: only these folders are checked out.</param>
	/// <exception cref="PluginException">The source cannot be read, is not a marketplace, or another marketplace has its name.</exception>
	public async Task<MarketplaceInfo> AddMarketplaceAsync(string source, PluginScope scope = PluginScope.User, IReadOnlyList<string>? sparse = null, CancellationToken cancellationToken = default)
	{
		RequireScope(scope);
		var parsed = ParseSource(source, sparse);
		var staging = NewStaging();
		try
		{
			var location = await FetchMarketplaceAsync(parsed, staging, cancellationToken).ConfigureAwait(false);
			var manifest = MarketplaceManifest.Read(location, out var error) ?? throw new PluginException(error!);
			var known = KnownMarketplaces.Read(_layout.KnownMarketplacesFile);
			if (known.Find(manifest.Name) is { } existing && !SameSource(existing.Source, parsed))
				throw new PluginException($"A marketplace named \"{manifest.Name}\" is already added from {Describe(existing.Source)}. Remove it first: beancode plugin marketplace remove {manifest.Name}");
			if (parsed.Kind != "directory")
			{
				var target = Path.Combine(_layout.MarketplacesFolder, PluginLayout.Segment(manifest.Name));
				ReplaceFolder(location, target);
				location = target;
			}
			known.Put(new KnownMarketplace(manifest.Name, parsed.Json, location, PluginJson.Now()));
			known.Save();
			_settings.SetMarketplace(scope, manifest.Name, parsed.Json);
			return Info(known.Find(manifest.Name)!);
		}
		finally
		{
			Delete(staging);
		}
	}

	/// <summary>
	/// The marketplaces this project's settings declare (<c>extraKnownMarketplaces</c> of <c>.beancode/settings.json</c> and
	/// <c>.beancode/settings.local.json</c>) that were not added on this machine: each name with where it comes from.
	/// </summary>
	public IReadOnlyList<KeyValuePair<string, string>> MissingProjectMarketplaces()
	{
		if (Project is null)
			return [];
		var known = KnownMarketplaces.Read(_layout.KnownMarketplacesFile);
		var missing = new List<KeyValuePair<string, string>>();
		foreach (var s in new[] { PluginScope.Project, PluginScope.Local })
			foreach (var (name, source) in _settings.Marketplaces(s))
				if (known.Find(name) is null && !missing.Any(m => m.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
					missing.Add(KeyValuePair.Create(name, Describe(source)));
		return missing;
	}

	/// <summary>Adds a marketplace that a settings file declares, from the source written there, without writing the settings again.</summary>
	public async Task<MarketplaceInfo> AddDeclaredMarketplaceAsync(string name, CancellationToken cancellationToken = default)
	{
		var declared = AllScopes().SelectMany(s => _settings.Marketplaces(s)).FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
		if (declared.Source is null)
			throw new PluginException($"No settings file declares a marketplace named \"{name}\".");
		var spec = SourceFromJson(declared.Source);
		var staging = NewStaging();
		try
		{
			var location = await FetchMarketplaceAsync(spec, staging, cancellationToken).ConfigureAwait(false);
			var manifest = MarketplaceManifest.Read(location, out var error) ?? throw new PluginException(error!);
			if (!manifest.Name.Equals(declared.Name, StringComparison.OrdinalIgnoreCase))
				throw new PluginException($"The settings call the marketplace \"{declared.Name}\", but its marketplace.json says \"{manifest.Name}\".");
			if (spec.Kind != "directory")
			{
				var target = Path.Combine(_layout.MarketplacesFolder, PluginLayout.Segment(manifest.Name));
				ReplaceFolder(location, target);
				location = target;
			}
			var known = KnownMarketplaces.Read(_layout.KnownMarketplacesFile);
			known.Put(new KnownMarketplace(manifest.Name, declared.Source, location, PluginJson.Now()));
			known.Save();
			return Info(known.Find(manifest.Name)!);
		}
		finally
		{
			Delete(staging);
		}
	}

	/// <summary>The marketplaces that were added, with what each lists.</summary>
	public IReadOnlyList<MarketplaceInfo> ListMarketplaces() => [.. KnownMarketplaces.Read(_layout.KnownMarketplacesFile).Items.Select(Info)];

	/// <summary>
	/// Removes a marketplace and, as Claude Code does, uninstalls every plugin installed from it (its data is deleted too). With <paramref name="scope"/>
	/// only that settings file's declaration is removed, and the marketplace stays while another scope still declares it.
	/// </summary>
	/// <returns>The ids of the plugins that were uninstalled.</returns>
	public IReadOnlyList<string> RemoveMarketplace(string name, PluginScope? scope = null)
	{
		var known = KnownMarketplaces.Read(_layout.KnownMarketplacesFile);
		var marketplace = known.Find(name);
		var declaredIn = AllScopes().Where(s => _settings.Marketplaces(s).Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToList();
		if (marketplace is null && declaredIn.Count == 0)
			throw new PluginException($"There is no marketplace named \"{name}\". See beancode plugin marketplace list.");
		var actualName = marketplace?.Name ?? name;
		foreach (var s in scope is { } only ? [only] : declaredIn)
			_settings.SetMarketplace(s, actualName, null);
		if (scope is not null && AllScopes().Any(s => _settings.Marketplaces(s).Any(m => m.Name.Equals(actualName, StringComparison.OrdinalIgnoreCase))))
			return [];
		var removed = new List<string>();
		var installed = InstalledPlugins.Read(_layout.InstalledPluginsFile);
		foreach (var (id, entries) in installed.Plugins.ToList())
		{
			if (!MarketplaceOf(id).Equals(actualName, StringComparison.OrdinalIgnoreCase))
				continue;
			foreach (var entry in entries.ToList())
				SettingsFor(entry).SetEnabled(entry.Scope, id, null);
			installed.Remove(id, _ => true);
			removed.Add(id);
			Delete(_layout.CacheFor(actualName, NameOf(id)));
			Delete(_layout.DataFor(id));
		}
		installed.Save();
		if (marketplace is not null)
		{
			known.Remove(actualName);
			known.Save();
			if (Paths.Inside(marketplace.InstallLocation, _layout.MarketplacesFolder))
				Delete(marketplace.InstallLocation);
		}
		return removed;
	}

	/// <summary>Fetches the newest version of one marketplace, or of all of them; a folder marketplace is read where it is. Returns how each went.</summary>
	public async Task<IReadOnlyList<MarketplaceInfo>> UpdateMarketplacesAsync(string? name = null, CancellationToken cancellationToken = default)
	{
		var known = KnownMarketplaces.Read(_layout.KnownMarketplacesFile);
		var chosen = name is null ? known.Items.ToList() : [known.Find(name) ?? throw new PluginException($"There is no marketplace named \"{name}\".")];
		var results = new List<MarketplaceInfo>();
		foreach (var marketplace in chosen)
		{
			string? error = null;
			try
			{
				await RefreshAsync(marketplace, cancellationToken).ConfigureAwait(false);
				known.Put(marketplace with { LastUpdated = PluginJson.Now() });
			}
			catch (PluginException e) when (name is null)
			{
				error = e.Message;
			}
			results.Add(Info(known.Find(marketplace.Name)!) with { Error = error });
		}
		known.Save();
		return results;
	}

	async Task RefreshAsync(KnownMarketplace marketplace, CancellationToken ct)
	{
		var source = marketplace.Source;
		switch (marketplace.Kind)
		{
			case "github" or "git":
				if (Directory.Exists(Path.Combine(marketplace.InstallLocation, ".git")))
					await PluginGit.PullAsync(marketplace.InstallLocation, PluginJson.String(source, "ref"), ct).ConfigureAwait(false);
				else
				{
					var staging = NewStaging();
					try
					{
						var fetched = await FetchMarketplaceAsync(SourceFromJson(source), staging, ct).ConfigureAwait(false);
						ReplaceFolder(fetched, marketplace.InstallLocation);
					}
					finally
					{
						Delete(staging);
					}
				}
				break;
			case "url":
				var downloaded = NewStaging();
				try
				{
					var folder = await FetchMarketplaceAsync(SourceFromJson(source), downloaded, ct).ConfigureAwait(false);
					ReplaceFolder(folder, marketplace.InstallLocation);
				}
				finally
				{
					Delete(downloaded);
				}
				break;
		}
		if (MarketplaceManifest.Read(marketplace.InstallLocation, out var error) is null)
			throw new PluginException(error!);
	}

	// ---- plugins ----

	/// <summary>
	/// Installs a plugin (<c>NAME@MARKETPLACE</c>, or <c>NAME</c> when one marketplace lists it) in <paramref name="scope"/>: fetches it, copies it to
	/// <c>cache/MARKETPLACE/NAME/VERSION</c>, records it in <c>installed_plugins.json</c> and turns it on in that scope's settings. Installing again in
	/// the same scope replaces the installation.
	/// </summary>
	/// <param name="confirm">
	/// Asked before anything is written when the plugin has command hooks or MCP servers started as programs (they run on the machine without
	/// asking): false cancels. Null installs without asking.
	/// </param>
	/// <exception cref="PluginException">Not found, a kind of source BeanCode cannot fetch, a plugin that cannot be read, or the person said no.</exception>
	public async Task<InstalledPluginInfo> InstallAsync(string plugin, PluginScope scope = PluginScope.User, Func<IReadOnlyList<PluginRisk>, CancellationToken, Task<bool>>? confirm = null,
		CancellationToken cancellationToken = default)
	{
		RequireScope(scope);
		var (name, marketplace, entry, manifestRoot) = Resolve(plugin);
		var id = entry.Name + "@" + marketplace.Name;
		var staging = NewStaging();
		try
		{
			var fetched = await FetchPluginAsync(entry, marketplace, manifestRoot, staging, cancellationToken).ConfigureAwait(false);
			var manifest = PluginManifest.Read(fetched.Folder, out var error) ?? throw new PluginException($"{id} cannot be installed: {error}");
			var components = PluginComponents.Scan(fetched.Folder, manifest);
			var risks = Risks(components);
			if (confirm is not null && risks.Count > 0 && !await confirm(risks, cancellationToken).ConfigureAwait(false))
				throw new PluginException($"{id} was not installed.");
			var version = manifest.Version ?? entry.Version ?? (fetched.Sha is { } sha ? sha[..Math.Min(12, sha.Length)] : "unknown");
			var target = _layout.CacheFor(marketplace.Name, entry.Name, version);
			CopyFolder(fetched.Folder, target);
			var installed = InstalledPlugins.Read(_layout.InstalledPluginsFile);
			var now = PluginJson.Now();
			var previous = installed.EntriesOf(id).FirstOrDefault(e => e.Scope == scope && InstalledPlugins.SameProject(e.ProjectPath, ProjectFor(scope)));
			var record = new InstalledEntry(scope, target, version, previous?.InstalledAt ?? now, now, fetched.Sha, ProjectFor(scope));
			installed.Put(id, record);
			installed.Save();
			_settings.SetEnabled(scope, id, true);
			if (previous is not null && !Paths.Same(previous.InstallPath, target))
				DeleteUnused(installed, id, previous.InstallPath);
			return InfoOf(id, record, manifest, components);
		}
		finally
		{
			Delete(staging);
		}
	}

	/// <summary>What a plugin would run on the machine (hooks, MCP programs), for the question before it is installed.</summary>
	static List<PluginRisk> Risks(PluginComponents components)
	{
		var risks = new List<PluginRisk>();
		foreach (var hook in components.Hooks)
			risks.Add(new PluginRisk("hook", hook.Matcher is null ? hook.Event : $"{hook.Event} ({hook.Matcher})",
				hook.Args is { Count: > 0 } args ? hook.Command + " " + string.Join(' ', args) : hook.Command));
		foreach (var (server, config) in components.McpServers)
			if (PluginJson.String(config, "command") is { } command)
				risks.Add(new PluginRisk("mcp", server, config["args"] is JsonArray { Count: > 0 } args ? command + " " + string.Join(' ', args.Select(a => a?.ToString())) : command));
		return risks;
	}

	/// <summary>Turns a plugin on or off in a scope (<c>enabledPlugins</c>). Without a scope, the one it is installed in; installed in several, the scope must be given.</summary>
	/// <returns>The scope that was written.</returns>
	public PluginScope SetEnabled(string plugin, bool enabled, PluginScope? scope = null)
	{
		var id = InstalledId(plugin);
		var entries = InstalledPlugins.Read(_layout.InstalledPluginsFile).EntriesOf(id).Where(e => e.AppliesTo(Project)).ToList();
		PluginScope chosen;
		if (scope is { } given)
		{
			RequireScope(given);
			chosen = given;
		}
		else if (entries.Count == 1)
			chosen = entries[0].Scope;
		else if (entries.Count == 0)
			throw new PluginException($"{id} is not installed here. Install it with beancode plugin install {id}");
		else
			throw new PluginException($"{id} is installed in several scopes ({string.Join(", ", entries.Select(e => Scopes.Name(e.Scope)))}); say which with --scope.");
		_settings.SetEnabled(chosen, id, enabled);
		return chosen;
	}

	/// <summary>Turns off every plugin installed here, each in the scopes it is installed in. Returns their ids.</summary>
	public IReadOnlyList<string> DisableAll(PluginScope? scope = null)
	{
		var ids = new List<string>();
		foreach (var (id, entries) in InstalledPlugins.Read(_layout.InstalledPluginsFile).Plugins)
			foreach (var entry in entries.Where(e => e.AppliesTo(Project) && (scope is null || e.Scope == scope)))
			{
				_settings.SetEnabled(entry.Scope, id, false);
				if (!ids.Contains(id))
					ids.Add(id);
			}
		return ids;
	}

	/// <summary>
	/// Uninstalls a plugin from a scope: its installation and its <c>enabledPlugins</c> key go. When no scope is left, its cached copy and (unless
	/// <paramref name="keepData"/>) its data folder are deleted.
	/// </summary>
	/// <returns>True when no installation of the plugin is left anywhere.</returns>
	public bool Uninstall(string plugin, PluginScope scope = PluginScope.User, bool keepData = false)
	{
		RequireScope(scope);
		var id = InstalledId(plugin);
		var installed = InstalledPlugins.Read(_layout.InstalledPluginsFile);
		var removed = installed.Remove(id, e => e.Scope == scope && InstalledPlugins.SameProject(e.ProjectPath, ProjectFor(scope)));
		if (removed.Count == 0)
			throw new PluginException($"{id} is not installed in the {Scopes.Name(scope)} scope{(scope == PluginScope.User ? "" : " of this project")}.");
		installed.Save();
		_settings.SetEnabled(scope, id, null);
		foreach (var entry in removed)
			DeleteUnused(installed, id, entry.InstallPath);
		if (installed.EntriesOf(id).Count > 0)
			return false;
		Delete(_layout.CacheFor(MarketplaceOf(id), NameOf(id)));
		if (!keepData)
			Delete(_layout.DataFor(id));
		return true;
	}

	/// <summary>
	/// Updates a plugin: its marketplace is fetched again, and when the plugin's version or commit changed the new one is copied to the cache and
	/// every installation here (or the one of <paramref name="scope"/>) points at it. The old copy is deleted once nothing uses it.
	/// </summary>
	/// <returns>The new installation, or null when it was up to date.</returns>
	public async Task<InstalledPluginInfo?> UpdateAsync(string plugin, PluginScope? scope = null, CancellationToken cancellationToken = default)
	{
		var id = InstalledId(plugin);
		var installed = InstalledPlugins.Read(_layout.InstalledPluginsFile);
		var entries = installed.EntriesOf(id).Where(e => e.AppliesTo(Project) && (scope is null || e.Scope == scope)).ToList();
		if (entries.Count == 0)
			throw new PluginException($"{id} is not installed here{(scope is { } s ? $" in the {Scopes.Name(s)} scope" : "")}.");
		if (PluginDirectory.IsDirectory(MarketplaceOf(id)))
		{
			// The directory's listing as it is now: a newer reviewed commit is an update.
			var kept = PluginDirectory.Remembered(_layout.Root, NameOf(id));
			if (kept is not null && PluginJson.String(kept, "directoryId") is { } directoryId
				&& await PluginDirectory.GetAsync(directoryId, cancellationToken).ConfigureAwait(false) is { } current)
				PluginDirectory.Remember(_layout.Root, current);
		}
		else
			await UpdateMarketplacesAsync(MarketplaceOf(id), cancellationToken).ConfigureAwait(false);
		var (_, marketplace, entry, manifestRoot) = Resolve(id);
		var staging = NewStaging();
		try
		{
			var fetched = await FetchPluginAsync(entry, marketplace, manifestRoot, staging, cancellationToken).ConfigureAwait(false);
			var manifest = PluginManifest.Read(fetched.Folder, out var error) ?? throw new PluginException($"{id} cannot be updated: {error}");
			var version = manifest.Version ?? entry.Version ?? (fetched.Sha is { } sha ? sha[..Math.Min(12, sha.Length)] : "unknown");
			if (entries.All(e => e.Version == version && (fetched.Sha is null || e.GitCommitSha == fetched.Sha) && Directory.Exists(e.InstallPath)))
				return null;
			var target = _layout.CacheFor(marketplace.Name, entry.Name, version);
			CopyFolder(fetched.Folder, target);
			var now = PluginJson.Now();
			InstalledEntry? last = null;
			foreach (var old in entries)
				installed.Put(id, last = old with { InstallPath = target, Version = version, LastUpdated = now, GitCommitSha = fetched.Sha });
			installed.Save();
			foreach (var old in entries)
				if (!Paths.Same(old.InstallPath, target))
					DeleteUnused(installed, id, old.InstallPath);
			return InfoOf(id, last!, manifest, PluginComponents.Scan(target, manifest));
		}
		finally
		{
			Delete(staging);
		}
	}

	/// <summary>Every installation of every plugin that counts here (the person's, and the project's and local ones of this project).</summary>
	public IReadOnlyList<InstalledPluginInfo> List()
	{
		var list = new List<InstalledPluginInfo>();
		foreach (var (id, entries) in InstalledPlugins.Read(_layout.InstalledPluginsFile).Plugins)
			foreach (var entry in entries.Where(e => e.AppliesTo(Project)))
			{
				var manifest = Directory.Exists(entry.InstallPath) ? PluginManifest.Read(entry.InstallPath, out _) : null;
				var components = manifest is null ? null : PluginComponents.Scan(entry.InstallPath, manifest);
				list.Add(InfoOf(id, entry, manifest, components));
			}
		return list;
	}

	/// <summary>The parts of an installed plugin (by id or name), or of the plugin in a folder.</summary>
	public PluginDetails Details(string plugin)
	{
		string root, id;
		if (Directory.Exists(plugin) && (File.Exists(PluginManifest.PathIn(plugin)) || Directory.Exists(Path.Combine(plugin, "skills"))))
		{
			root = Path.GetFullPath(plugin);
			id = "";
		}
		else
		{
			id = InstalledId(plugin);
			var entries = InstalledPlugins.Read(_layout.InstalledPluginsFile).EntriesOf(id);
			var entry = entries.Where(e => e.AppliesTo(Project)).OrderByDescending(e => e.Scope).FirstOrDefault() ?? entries.FirstOrDefault()
				?? throw new PluginException($"{plugin} is not installed.");
			root = entry.InstallPath;
		}
		var manifest = PluginManifest.Read(root, out var error) ?? throw new PluginException(error!);
		return DetailsOf(id.Length > 0 ? id : manifest.Name + "@inline", root, manifest);
	}

	/// <summary>What a plugin folder brings: its parts by kind, what BeanCode does not run, and what is wrong.</summary>
	static PluginDetails DetailsOf(string id, string root, PluginManifest manifest)
	{
		var components = PluginComponents.Scan(root, manifest);
		var set = new PluginSet([new LoadedPlugin(id, manifest.Name, "", root, "", manifest.Version, "", manifest, components)], [], []);
		var skills = new SkillLibrary(new Workspace(root), new SkillSourcesOptions()) { Plugins = () => set.Plugins };
		var agents = new AgentLibrary(new Workspace(root)) { Plugins = () => set.Plugins };
		var agentNames = agents.Load().Keys.Where(k => agents.PluginOrigins.ContainsKey(k)).ToList();
		var (skillNames, commandNames) = components.Names();
		return new PluginDetails(id, manifest.Name, manifest.Version, manifest.Description, root,
			[.. skills.List().Where(s => s.Source == SkillSource.Plugin).Select(s => s.Name)],
			agentNames,
			[.. components.Hooks.Select(h => h.Matcher is null ? $"{h.Event}: {h.Command}" : $"{h.Event} ({h.Matcher}): {h.Command}")],
			[.. components.McpServers.Select(s => $"{s.Name}: {(PluginJson.String(s.Config, "command") is { } command ? command : PluginJson.String(s.Config, "url"))}")],
			components.Ignored, components.Warnings)
		{
			SkillNames = skillNames,
			CommandNames = commandNames,
			AgentNames = [.. agentNames.Select(n => n[(n.IndexOf(':') + 1)..])],
			HookEvents = [.. components.Hooks.Select(h => h.Event).Distinct()],
			McpServerNames = [.. components.McpServers.Select(s => s.Name)],
			LspServers = components.LspServers,
			Author = components.Author,
			Homepage = components.Homepage,
		};
	}

	/// <summary>
	/// What a plugin a marketplace lists would bring, read from its folder when its source is a path inside the marketplace; null when it must be
	/// fetched first (Claude Code says then "Components will be discovered at installation").
	/// </summary>
	public PluginDetails? Preview(string plugin)
	{
		try
		{
			var (_, marketplace, entry, root) = Resolve(plugin);
			if (entry.SourceKind != "path")
				return null;
			var manifest = MarketplaceManifest.Read(root, out _);
			var relative = entry.Source!.GetValue<string>();
			var baseFolder = relative.StartsWith("./", StringComparison.Ordinal) || relative.StartsWith("../", StringComparison.Ordinal) || manifest?.PluginRoot is null ? root : Path.Combine(root, manifest.PluginRoot);
			var folder = Path.GetFullPath(Path.Combine(baseFolder, relative));
			if (!Paths.Inside(folder, root) || !Directory.Exists(folder) || PluginManifest.Read(folder, out _) is not { } pluginManifest)
				return null;
			return DetailsOf(entry.Name + "@" + marketplace.Name, folder, pluginManifest);
		}
		catch (PluginException)
		{
			return null;
		}
	}

	/// <summary>What is wrong now: marketplaces that cannot be read, and installed plugins that cannot be read or name parts that are not there.</summary>
	public IReadOnlyList<PluginError> Errors()
	{
		var errors = new List<PluginError>();
		foreach (var marketplace in ListMarketplaces())
			if (marketplace.Error is { } error)
				errors.Add(new PluginError("marketplace", marketplace.Name, null, error, "Enter opens it in Marketplaces, where you can update it now or remove it."));
		foreach (var (id, entries) in InstalledPlugins.Read(_layout.InstalledPluginsFile).Plugins)
			foreach (var entry in entries.Where(e => e.AppliesTo(Project)))
			{
				if (!Directory.Exists(entry.InstallPath))
				{
					errors.Add(new PluginError("plugin", id, Scopes.Name(entry.Scope), $"plugin folder not found: {entry.InstallPath}", "Install it again, or uninstall it."));
					continue;
				}
				if (PluginManifest.Read(entry.InstallPath, out var manifestError) is not { } manifest)
				{
					errors.Add(new PluginError("plugin", id, Scopes.Name(entry.Scope), manifestError!, "Check the plugin's .claude-plugin/plugin.json."));
					continue;
				}
				foreach (var warning in PluginComponents.Scan(entry.InstallPath, manifest).Warnings)
					errors.Add(new PluginError("plugin", id, Scopes.Name(entry.Scope), warning,
						warning.Contains("path not found", StringComparison.Ordinal) ? "Check that the path in your manifest or marketplace config is correct" : null));
			}
		return errors;
	}

	/// <summary>The plugins marked as favorites on the plugin screen.</summary>
	public bool IsFavorite(string plugin) => PluginState.In(_layout.Root).IsFavorite(plugin);

	/// <summary>Marks or unmarks a plugin as a favorite (the "Favorites" group of the plugin screen).</summary>
	public void SetFavorite(string plugin, bool favorite) => PluginState.In(_layout.Root).SetFavorite(plugin, favorite);

	/// <summary>When a session last loaded the plugin; null when none did.</summary>
	public DateTimeOffset? LastUsed(string plugin) => PluginState.In(_layout.Root).LastUsed(plugin);

	/// <summary>True when a plugin's MCP server is turned off in this project.</summary>
	public bool IsMcpServerDisabled(string plugin, string server) =>
		Project is not null && PluginState.In(_layout.Root).DisabledMcpServers(Project).Contains(PluginState.McpKey(plugin, server));

	/// <summary>Turns one MCP server of a plugin off or on in this project; the next session (or <c>/reload-plugins</c>) does not connect a server that is off.</summary>
	public void SetMcpServerEnabled(string plugin, string server, bool enabled)
	{
		if (Project is null)
			throw new PluginException("Turning off an MCP server needs a project folder.");
		PluginState.In(_layout.Root).SetMcpServerDisabled(Project, PluginState.McpKey(plugin, server), !enabled);
	}

	/// <summary>Checks a <c>plugin.json</c> or <c>marketplace.json</c> (or the folder that holds one) against what BeanCode reads.</summary>
	public static PluginValidation Validate(string path)
	{
		var full = Path.GetFullPath(path);
		var errors = new List<string>();
		var warnings = new List<string>();
		string root;
		if (File.Exists(full))
			root = Path.GetFileName(Path.GetDirectoryName(full)) == PluginManifest.Folder ? Path.GetDirectoryName(Path.GetDirectoryName(full))! : Path.GetDirectoryName(full)!;
		else if (Directory.Exists(full))
			root = Path.GetFileName(full) == PluginManifest.Folder ? Path.GetDirectoryName(full)! : full;
		else
			return new PluginValidation(full, "unknown", [$"{path} does not exist"], []);
		var isMarketplace = File.Exists(MarketplaceManifest.PathIn(root)) && (!File.Exists(PluginManifest.PathIn(root)) || Path.GetFileName(full) == MarketplaceManifest.FileName);
		if (isMarketplace)
		{
			if (MarketplaceManifest.Read(root, out var error) is not { } manifest)
				return new PluginValidation(root, "marketplace", [error!], []);
			if (manifest.Description is null)
				warnings.Add("the marketplace has no description");
			foreach (var plugin in manifest.Plugins)
			{
				if (PluginManifest.NameProblem(plugin.Name) is { } problem)
					errors.Add($"plugin \"{plugin.Name}\": {problem}");
				if (!plugin.Supported)
					warnings.Add($"plugin \"{plugin.Name}\": source \"{plugin.SourceKind}\" cannot be installed by BeanCode");
				else if (plugin.SourceKind == "path" && plugin.Source?.GetValue<string>() is { } relative)
				{
					var folder = Path.GetFullPath(Path.Combine(root, manifest.PluginRoot ?? "", relative));
					if (!Paths.Inside(folder, root))
						errors.Add($"plugin \"{plugin.Name}\": its folder {relative} is outside the marketplace");
					else if (!Directory.Exists(folder))
						errors.Add($"plugin \"{plugin.Name}\": its folder {relative} does not exist");
					else if (PluginManifest.Read(folder, out var pluginError) is null)
						errors.Add($"plugin \"{plugin.Name}\": {pluginError}");
				}
			}
			return new PluginValidation(root, "marketplace", errors, warnings);
		}
		if (PluginManifest.Read(root, out var manifestError) is not { } pluginManifest)
			return new PluginValidation(root, "plugin", [manifestError!], []);
		if (!pluginManifest.HasFile)
			warnings.Add($"no {PluginManifest.Folder}/{PluginManifest.FileName}: the folder name is the plugin's name");
		var components = PluginComponents.Scan(root, pluginManifest);
		errors.AddRange(components.Warnings);
		warnings.AddRange(components.Ignored.Select(i => "not run by BeanCode: " + i));
		if (pluginManifest.Description is null)
			warnings.Add("the plugin has no description");
		return new PluginValidation(root, "plugin", errors, warnings);
	}

	// ---- reading what is installed ----

	InstalledPluginInfo InfoOf(string id, InstalledEntry entry, PluginManifest? manifest, PluginComponents? components)
	{
		bool? Value(PluginScope s) => (s == PluginScope.User || Project is not null) && _settings.Enabled(s).TryGetValue(id, out var v) ? v : null;
		var enabled = Value(PluginScope.Local) ?? Value(PluginScope.Project) ?? Value(PluginScope.User) ?? manifest?.DefaultEnabled ?? true;
		return new InstalledPluginInfo(id, entry.Version, entry.Scope, enabled, entry.InstallPath, entry.InstalledAt, entry.LastUpdated, entry.ProjectPath, entry.GitCommitSha,
			[.. (components?.McpServers ?? []).Select(s => s.Name)]);
	}

	MarketplaceInfo Info(KnownMarketplace known)
	{
		var manifest = MarketplaceManifest.Read(known.InstallLocation, out var error);
		var declared = AllScopes().Where(s => _settings.Marketplaces(s).Any(m => m.Name.Equals(known.Name, StringComparison.OrdinalIgnoreCase))).ToList();
		return new MarketplaceInfo(known.Name, known.Kind, Describe(known.Source), known.InstallLocation, known.LastUpdated, declared,
			[.. (manifest?.Plugins ?? []).Select(p => new MarketplacePluginInfo(p.Name, p.Description, p.Version, p.SourceKind, p.Supported)
			{
				Author = p.Raw["author"] switch
				{
					JsonObject author => PluginJson.String(author, "name"),
					JsonValue value when value.TryGetValue<string>(out var text) => text,
					_ => null,
				},
				Homepage = PluginJson.String(p.Raw, "homepage"),
				GitHubRepo = p.Source is JsonObject gh && PluginJson.String(gh, "source") == "github" ? PluginJson.String(gh, "repo") : null,
				RepositoryUrl = p.Source is JsonObject git && PluginJson.String(git, "source") is "url" or "git-subdir" ? PluginJson.String(git, "url") : null,
				RepositoryPath = p.Source is JsonObject sub && PluginJson.String(sub, "source") == "git-subdir" ? PluginJson.String(sub, "path")
					: p.Source is JsonValue relative && relative.TryGetValue<string>(out var folder) ? folder : null,
				DeclaresComponents = new[] { "commands", "agents", "skills", "hooks", "mcpServers", "lspServers", "outputStyles" }.Any(k => p.Raw[k] switch
				{
					JsonArray list => list.Count > 0,
					JsonObject map => map.Count > 0,
					JsonValue text => text.TryGetValue<string>(out var t) && t.Length > 0,
					_ => false,
				}),
			})], manifest is null ? error : null);
	}

	/// <summary>The id of an installed plugin from an id or a bare name; a name installed from several marketplaces must be given with its marketplace.</summary>
	string InstalledId(string plugin)
	{
		plugin = plugin.Trim();
		var installed = InstalledPlugins.Read(_layout.InstalledPluginsFile);
		if (plugin.Contains('@'))
			return installed.Plugins.FirstOrDefault(p => p.Id.Equals(plugin, StringComparison.OrdinalIgnoreCase)).Id ?? plugin;
		var matches = installed.Plugins.Where(p => NameOf(p.Id).Equals(plugin, StringComparison.OrdinalIgnoreCase)).Select(p => p.Id).ToList();
		return matches.Count switch
		{
			1 => matches[0],
			0 => throw new PluginException($"{plugin} is not installed. See beancode plugin list."),
			_ => throw new PluginException($"{plugin} is installed from several marketplaces ({string.Join(", ", matches)}); give the full id."),
		};
	}

	/// <summary>The marketplace entry of a plugin, from <c>NAME@MARKETPLACE</c> or a name one marketplace lists.</summary>
	(string Name, KnownMarketplace Marketplace, MarketplaceEntry Entry, string ManifestRoot) Resolve(string plugin)
	{
		plugin = plugin.Trim();
		var known = KnownMarketplaces.Read(_layout.KnownMarketplacesFile);
		var at = plugin.LastIndexOf('@');
		if (at > 0)
		{
			var name = plugin[..at];
			var marketplaceName = plugin[(at + 1)..];
			if (PluginDirectory.IsDirectory(marketplaceName))
			{
				// The Anthropic Directory is no added marketplace: its plugins are installed from the listing kept when they were installed.
				var kept = PluginDirectory.Remembered(_layout.Root, name) ?? throw new PluginException($"Install {name} from the Discover tab of /plugin: the {PluginDirectory.DisplayName} is read there.");
				return (name, DirectoryMarketplace, DirectoryEntry(kept), "");
			}
			var marketplace = known.Find(marketplaceName) ?? throw new PluginException($"There is no marketplace named \"{marketplaceName}\". Add it with beancode plugin marketplace add <source>.");
			var manifest = MarketplaceManifest.Read(marketplace.InstallLocation, out var error) ?? throw new PluginException(error!);
			var entry = manifest.Find(name) ?? throw new PluginException($"The marketplace \"{marketplace.Name}\" has no plugin named \"{name}\".");
			return (name, marketplace, entry, marketplace.InstallLocation);
		}
		var found = new List<(KnownMarketplace, MarketplaceEntry)>();
		foreach (var marketplace in known.Items)
			if (MarketplaceManifest.Read(marketplace.InstallLocation, out _)?.Find(plugin) is { } entry)
				found.Add((marketplace, entry));
		return found.Count switch
		{
			1 => (plugin, found[0].Item1, found[0].Item2, found[0].Item1.InstallLocation),
			0 => throw new PluginException($"No marketplace that was added lists a plugin named \"{plugin}\". See beancode plugin marketplace list."),
			_ => throw new PluginException($"Several marketplaces list \"{plugin}\": {string.Join(", ", found.Select(f => plugin + "@" + f.Item1.Name))}. Give the full id."),
		};
	}

	static readonly KnownMarketplace DirectoryMarketplace = new(PluginDirectory.MarketplaceName, new JsonObject { ["source"] = "directory-catalog" }, "", "");

	static MarketplaceEntry DirectoryEntry(JsonObject json) =>
		new(PluginJson.String(json, "name")!, json["source"]?.DeepClone(), PluginJson.String(json, "description"), PluginJson.String(json, "version"), json);

	/// <summary>
	/// Installs a plugin the Anthropic Directory lists, from its repository at the commit the directory lists, as <c>NAME@anthropic-plugin-directory</c>.
	/// The listing is kept (<c>directory.json</c>) for updates.
	/// </summary>
	/// <exception cref="PluginException">The repository could not be fetched or the plugin cannot be read.</exception>
	public async Task<InstalledPluginInfo> InstallAsync(DirectoryListing listing, PluginScope scope = PluginScope.User, CancellationToken cancellationToken = default)
	{
		PluginDirectory.Remember(_layout.Root, listing);
		return await InstallAsync(listing.PluginId, scope, null, cancellationToken).ConfigureAwait(false);
	}

	// ---- fetching ----

	/// <summary>A marketplace source given on the command line, as Claude Code records it (<c>{"source": "github", "repo": …}</c>…).</summary>
	sealed record SourceSpec(string Kind, JsonObject Json, string? Url, string? Folder, string? Reference, IReadOnlyList<string>? Sparse);

	SourceSpec ParseSource(string text, IReadOnlyList<string>? sparse)
	{
		text = text.Trim();
		if (text.Length == 0)
			throw new PluginException("No marketplace source given. Try: owner/repo, https://…, or ./path");
		var expanded = text.StartsWith('~') ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), text[1..].TrimStart('/', '\\')) : text;
		var full = Path.GetFullPath(expanded, Project ?? Directory.GetCurrentDirectory());
		if (File.Exists(full) && Path.GetFileName(full) == MarketplaceManifest.FileName && Path.GetFileName(Path.GetDirectoryName(full)) == PluginManifest.Folder)
			full = Path.GetDirectoryName(Path.GetDirectoryName(full))!;
		if (Directory.Exists(full))
		{
			var folder = Paths.Full(full);
			return new SourceSpec("directory", new JsonObject { ["source"] = "directory", ["path"] = folder }, null, folder, null, null);
		}
		// owner/repo#branch and URL#branch name a branch or tag.
		string? reference = null;
		var bare = text;
		var hash = text.LastIndexOf('#');
		if (hash > 0 && hash < text.Length - 1 && !text.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
		{
			reference = text[(hash + 1)..];
			bare = text[..hash];
		}
		if (Regex.IsMatch(bare, @"^https?://", RegexOptions.IgnoreCase) && bare.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
			return new SourceSpec("url", new JsonObject { ["source"] = "url", ["url"] = bare }, bare, null, null, null);
		JsonObject WithExtras(JsonObject json)
		{
			if (reference is { Length: > 0 })
				json["ref"] = reference;
			if (sparse is { Count: > 0 })
				json["sparsePaths"] = new JsonArray([.. sparse.Select(s => (JsonNode)s)]);
			return json;
		}
		if (Regex.IsMatch(bare, @"^(https?|ssh|git|file)://", RegexOptions.IgnoreCase) || Regex.IsMatch(bare, @"^[\w.-]+@[\w.-]+:"))
			return new SourceSpec("git", WithExtras(new JsonObject { ["source"] = "git", ["url"] = bare }), bare, null, reference, sparse);
		if (Regex.IsMatch(bare, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$") && !bare.StartsWith('.'))
			return new SourceSpec("github", WithExtras(new JsonObject { ["source"] = "github", ["repo"] = bare }), $"https://github.com/{bare}.git", null, reference, sparse);
		if (text.StartsWith('.') || text.StartsWith('/') || text.StartsWith('~') || Path.IsPathRooted(text))
			throw new PluginException($"The folder {full} does not exist.");
		throw new PluginException($"Invalid marketplace source format: {text}. Try: owner/repo, https://..., or ./path");
	}

	static SourceSpec SourceFromJson(JsonObject source)
	{
		var kind = PluginJson.String(source, "source") ?? "";
		var sparse = source["sparsePaths"] is JsonArray list ? list.Select(n => n?.ToString() ?? "").Where(s => s.Length > 0).ToList() : null;
		return kind switch
		{
			"github" => new SourceSpec(kind, source, $"https://github.com/{PluginJson.String(source, "repo")}.git", null, PluginJson.String(source, "ref"), sparse),
			"git" => new SourceSpec(kind, source, PluginJson.String(source, "url"), null, PluginJson.String(source, "ref"), sparse),
			"url" => new SourceSpec(kind, source, PluginJson.String(source, "url"), null, null, null),
			"directory" => new SourceSpec(kind, source, null, PluginJson.String(source, "path"), null, null),
			_ => throw new PluginException($"The marketplace source \"{kind}\" is not supported by BeanCode."),
		};
	}

	/// <summary>Fetches a marketplace into <paramref name="staging"/> (a folder marketplace is read where it is). Returns the folder that holds its <c>.claude-plugin</c>.</summary>
	static async Task<string> FetchMarketplaceAsync(SourceSpec source, string staging, CancellationToken ct)
	{
		switch (source.Kind)
		{
			case "directory":
				return source.Folder!;
			case "url":
				string text;
				try
				{
					using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
					text = await http.GetStringAsync(source.Url, ct).ConfigureAwait(false);
				}
				catch (HttpRequestException e)
				{
					throw new PluginException($"{source.Url} could not be downloaded: {e.Message}");
				}
				catch (TaskCanceledException) when (!ct.IsCancellationRequested)
				{
					throw new PluginException($"{source.Url} could not be downloaded: no answer within 2 minutes.");
				}
				var json = PluginJson.ParseObject(text, out var error) ?? throw new PluginException($"{source.Url} is not valid JSON: {error}");
				var folder = Path.Combine(staging, "marketplace");
				PluginJson.WriteAtomic(MarketplaceManifest.PathIn(folder), json);
				return folder;
			default:
				var clone = Path.Combine(staging, "marketplace");
				await PluginGit.CloneAsync(source.Url!, clone, source.Reference, null, source.Sparse, ct).ConfigureAwait(false);
				return clone;
		}
	}

	/// <summary>Fetches a plugin's folder: within the marketplace for a relative path, else from its repository into <paramref name="staging"/>. The commit it came from, when it is in git.</summary>
	static async Task<(string Folder, string? Sha)> FetchPluginAsync(MarketplaceEntry entry, KnownMarketplace marketplace, string marketplaceRoot, string staging, CancellationToken ct)
	{
		if (!entry.Supported)
			throw new PluginException($"{entry.Name}@{marketplace.Name} uses the source type \"{entry.SourceKind}\", which BeanCode does not support yet (supported: {string.Join(", ", MarketplaceEntry.SupportedKinds)}).");
		var source = entry.Source as JsonObject;
		switch (entry.SourceKind)
		{
			case "path":
				var manifest = MarketplaceManifest.Read(marketplaceRoot, out _);
				var relative = entry.Source!.GetValue<string>();
				var baseFolder = relative.StartsWith("./", StringComparison.Ordinal) || relative.StartsWith("../", StringComparison.Ordinal) || manifest?.PluginRoot is null
					? marketplaceRoot : Path.Combine(marketplaceRoot, manifest.PluginRoot);
				var folder = Path.GetFullPath(Path.Combine(baseFolder, relative));
				if (!Paths.Inside(folder, marketplaceRoot))
					throw new PluginException($"{entry.Name}@{marketplace.Name}: its folder {relative} is outside the marketplace.");
				if (!Directory.Exists(folder))
					throw new PluginException($"{entry.Name}@{marketplace.Name}: its folder {relative} does not exist in the marketplace.");
				// A marketplace that is a git repository gives the commit, the version of a plugin that has none of its own.
				return (folder, Directory.Exists(Path.Combine(marketplaceRoot, ".git")) ? await PluginGit.HeadAsync(marketplaceRoot, ct).ConfigureAwait(false) : null);
			case "github":
				var repo = PluginJson.String(source, "repo") ?? throw new PluginException($"{entry.Name}@{marketplace.Name}: its github source has no repo.");
				return await CloneAsync($"https://github.com/{repo}.git", null).ConfigureAwait(false);
			case "url":
				return await CloneAsync(PluginJson.String(source, "url") ?? throw new PluginException($"{entry.Name}@{marketplace.Name}: its url source has no url."), null).ConfigureAwait(false);
			default: // git-subdir
				var path = PluginJson.String(source, "path")?.Trim().Trim('/') ?? "";
				return await CloneAsync(PluginJson.String(source, "url") ?? throw new PluginException($"{entry.Name}@{marketplace.Name}: its git-subdir source has no url."), path).ConfigureAwait(false);
		}

		async Task<(string, string?)> CloneAsync(string url, string? subfolder)
		{
			var clone = Path.Combine(staging, "plugin");
			await PluginGit.CloneAsync(url, clone, PluginJson.String(source, "ref"), PluginJson.String(source, "sha"), subfolder is { Length: > 0 } ? [subfolder] : null, ct).ConfigureAwait(false);
			var sha = await PluginGit.HeadAsync(clone, ct).ConfigureAwait(false);
			var folder = subfolder is { Length: > 0 } ? Path.GetFullPath(Path.Combine(clone, subfolder)) : clone;
			if (!Paths.Inside(folder, clone) || !Directory.Exists(folder))
				throw new PluginException($"{entry.Name}@{marketplace.Name}: {subfolder} is not a folder of {url}.");
			return (folder, sha);
		}
	}

	// ---- files ----

	string NewStaging()
	{
		var folder = Path.Combine(_layout.Root, ".staging", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	/// <summary>Copies a plugin's folder (without <c>.git</c>) to <paramref name="target"/>, replacing what was there.</summary>
	static void CopyFolder(string source, string target)
	{
		var temp = target + ".new-" + Guid.NewGuid().ToString("N")[..8];
		Copy(new DirectoryInfo(source), temp);
		DeleteQuietly(target);
		Directory.CreateDirectory(Path.GetDirectoryName(target)!);
		Directory.Move(temp, target);

		static void Copy(DirectoryInfo from, string to)
		{
			Directory.CreateDirectory(to);
			foreach (var file in from.EnumerateFiles())
				file.CopyTo(Path.Combine(to, file.Name), overwrite: true);
			foreach (var dir in from.EnumerateDirectories())
				if (dir.Name != ".git" && dir.LinkTarget is null)
					Copy(dir, Path.Combine(to, dir.Name));
		}
	}

	/// <summary>Puts <paramref name="source"/> in the place of <paramref name="target"/>.</summary>
	static void ReplaceFolder(string source, string target)
	{
		DeleteQuietly(target);
		Directory.CreateDirectory(Path.GetDirectoryName(target)!);
		Directory.Move(source, target);
	}

	/// <summary>Deletes a cached copy no installation points at any more.</summary>
	void DeleteUnused(InstalledPlugins installed, string id, string path)
	{
		if (!Paths.Inside(path, _layout.CacheFolder))
			return;
		if (installed.Plugins.SelectMany(p => p.Entries).Any(e => Paths.Same(e.InstallPath, path)))
			return;
		Delete(path);
	}

	/// <summary>Deletes a folder of the plugins folder, and the folders above it that it leaves empty (a marketplace's cache folder, the staging folder).</summary>
	void Delete(string path)
	{
		DeleteQuietly(path);
		if (!Paths.Inside(path, _layout.Root))
			return;
		for (var dir = Path.GetDirectoryName(Paths.Full(path)); dir is not null && Paths.Inside(dir, _layout.Root) && !Paths.Same(dir, _layout.Root); dir = Path.GetDirectoryName(dir))
		{
			try
			{
				if (!Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any())
					break;
				Directory.Delete(dir);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				break;
			}
		}
	}

	static void DeleteQuietly(string path)
	{
		try
		{
			if (Directory.Exists(path))
			{
				foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
					File.SetAttributes(file, FileAttributes.Normal);
				Directory.Delete(path, recursive: true);
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
	}

	// ---- small helpers ----

	void RequireScope(PluginScope scope)
	{
		if (scope != PluginScope.User && Project is null)
			throw new PluginException($"The {Scopes.Name(scope)} scope needs a project folder.");
	}

	string? ProjectFor(PluginScope scope) => scope == PluginScope.User ? null : Project;

	IEnumerable<PluginScope> AllScopes() => Project is null ? [PluginScope.User] : [PluginScope.User, PluginScope.Project, PluginScope.Local];

	/// <summary>The settings of an installation's project (another project's, for one that is not of this project).</summary>
	PluginSettings SettingsFor(InstalledEntry entry) => entry.ProjectPath is { } project && (Project is null || !Paths.Same(project, Project)) ? _settings with { ProjectRoot = project } : _settings;

	static string MarketplaceOf(string id) => id.Contains('@') ? id[(id.LastIndexOf('@') + 1)..] : "";

	static string NameOf(string id) => id.Contains('@') ? id[..id.LastIndexOf('@')] : id;

	static bool SameSource(JsonObject recorded, SourceSpec wanted)
	{
		if (wanted.Kind == "directory")
			return PluginJson.String(recorded, "source") == "directory" && PluginJson.String(recorded, "path") is { } path && Paths.Same(path, wanted.Folder!);
		return Describe(recorded).Equals(Describe(wanted.Json), StringComparison.OrdinalIgnoreCase);
	}

	static string Describe(JsonObject source) => (PluginJson.String(source, "source") ?? "") switch
	{
		"github" => PluginJson.String(source, "repo") + (PluginJson.String(source, "ref") is { } r ? "#" + r : ""),
		"git" => PluginJson.String(source, "url") + (PluginJson.String(source, "ref") is { } r ? "#" + r : ""),
		"url" => PluginJson.String(source, "url") ?? "",
		"directory" => PluginJson.String(source, "path") ?? "",
		var other => other,
	};
}
