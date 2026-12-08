using System.Text.Json.Nodes;

namespace BeanCode.Sdk
{
	/// <summary>Where a plugin is installed or a marketplace declared, as in Claude Code: for the person, for the project (shared through git) or for the person in this project only.</summary>
	public enum PluginScope
	{
		/// <summary>The person's own: <c>~/.beancode/settings.json</c>, every project.</summary>
		User,
		/// <summary>The project's: <c>.beancode/settings.json</c>, committed with the project.</summary>
		Project,
		/// <summary>The person's, in this project only: <c>.beancode/settings.local.json</c>, kept out of git.</summary>
		Local,
	}
}

namespace BeanCode.Harness.Skills.Plugins
{
	using BeanCode.Sdk;

	/// <summary>
	/// The folder that holds everything of plugins, laid out like Claude Code's <c>~/.claude/plugins</c>: <c>known_marketplaces.json</c>,
	/// <c>installed_plugins.json</c>, <c>marketplaces/NAME</c>, <c>cache/MARKETPLACE/PLUGIN/VERSION</c> and <c>data/ID</c>.
	/// </summary>
	internal sealed record PluginLayout(string Root)
	{
		public string KnownMarketplacesFile => Path.Combine(Root, "known_marketplaces.json");

		public string InstalledPluginsFile => Path.Combine(Root, "installed_plugins.json");

		public string MarketplacesFolder => Path.Combine(Root, "marketplaces");

		public string CacheFolder => Path.Combine(Root, "cache");

		public string DataRoot => Path.Combine(Root, "data");

		/// <summary>The persistent data folder of a plugin (<c>${CLAUDE_PLUGIN_DATA}</c>).</summary>
		public string DataFor(string id) => Path.Combine(DataRoot, Segment(id));

		/// <summary>The folder of every cached version of a plugin.</summary>
		public string CacheFor(string marketplace, string plugin) => Path.Combine(CacheFolder, Segment(marketplace), Segment(plugin));

		/// <summary>The folder of one cached version of a plugin.</summary>
		public string CacheFor(string marketplace, string plugin, string version) => Path.Combine(CacheFor(marketplace, plugin), Segment(version));

		/// <summary>A name made safe as one folder name: no separators, no "." or "..".</summary>
		public static string Segment(string name)
		{
			var safe = new string([.. name.Select(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) ? '-' : c)]).Trim();
			return safe is "" or "." or ".." ? "_" + safe : safe;
		}
	}

	/// <summary>One installation of a plugin in <c>installed_plugins.json</c>: one per scope (and per project for the project and local scopes).</summary>
	internal sealed record InstalledEntry(PluginScope Scope, string InstallPath, string? Version, string InstalledAt, string LastUpdated, string? GitCommitSha, string? ProjectPath)
	{
		public JsonObject ToJson()
		{
			var o = new JsonObject
			{
				["scope"] = Scopes.Name(Scope),
				["installPath"] = InstallPath,
				["version"] = Version ?? "unknown",
				["installedAt"] = InstalledAt,
				["lastUpdated"] = LastUpdated,
			};
			if (GitCommitSha is { Length: > 0 })
				o["gitCommitSha"] = GitCommitSha;
			if (ProjectPath is { Length: > 0 })
				o["projectPath"] = ProjectPath;
			return o;
		}

		public static InstalledEntry? FromJson(JsonNode? node)
		{
			if (node is not JsonObject o || Scopes.Parse(PluginJson.String(o, "scope")) is not { } scope || PluginJson.String(o, "installPath") is not { Length: > 0 } path)
				return null;
			return new InstalledEntry(scope, path, PluginJson.String(o, "version"), PluginJson.String(o, "installedAt") ?? "", PluginJson.String(o, "lastUpdated") ?? "",
				PluginJson.String(o, "gitCommitSha"), PluginJson.String(o, "projectPath"));
		}

		/// <summary>True when this installation counts for <paramref name="projectRoot"/>: a person's one always, a project's or local one only in its project.</summary>
		public bool AppliesTo(string? projectRoot) => Scope == PluginScope.User || projectRoot is not null && ProjectPath is not null && Paths.Same(ProjectPath, projectRoot);
	}

	/// <summary>The scope names Claude Code writes.</summary>
	internal static class Scopes
	{
		public static string Name(PluginScope scope) => scope switch
		{
			PluginScope.Project => "project",
			PluginScope.Local => "local",
			_ => "user",
		};

		public static PluginScope? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
		{
			"user" => PluginScope.User,
			"project" => PluginScope.Project,
			"local" => PluginScope.Local,
			_ => null,
		};
	}

	/// <summary>Comparing folders the way the file system does.</summary>
	internal static class Paths
	{
		static readonly StringComparison Comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

		public static string Normal(string path)
		{
			var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
			// /tmp and /var are /private/tmp... on macOS: the two names of one folder compare equal.
			return OperatingSystem.IsMacOS() && full.StartsWith("/private/", StringComparison.Ordinal) ? full["/private".Length..] : full;
		}

		/// <summary>The full path as it is written down (no trailing separator); <see cref="Normal"/> is only for comparing.</summary>
		public static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

		public static bool Same(string a, string b) => string.Equals(Normal(a), Normal(b), Comparison);

		/// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or inside it.</summary>
		public static bool Inside(string path, string folder)
		{
			var p = Normal(path);
			var f = Normal(folder);
			return string.Equals(p, f, Comparison) || p.StartsWith(f + Path.DirectorySeparatorChar, Comparison);
		}
	}

	/// <summary><c>installed_plugins.json</c> (version 2): the installations of each plugin id (<c>NAME@MARKETPLACE</c>), in the order they were added.</summary>
	internal sealed class InstalledPlugins
	{
		readonly string _path;

		InstalledPlugins(string path, List<(string Id, List<InstalledEntry> Entries)> plugins)
		{
			_path = path;
			Plugins = plugins;
		}

		public List<(string Id, List<InstalledEntry> Entries)> Plugins { get; }

		public static InstalledPlugins Read(string path)
		{
			var list = new List<(string, List<InstalledEntry>)>();
			if (PluginJson.ReadObject(path, out _) is { } root && root["plugins"] is JsonObject plugins)
				foreach (var (id, value) in plugins)
				{
					var entries = value is JsonArray array ? array.Select(InstalledEntry.FromJson).OfType<InstalledEntry>().ToList() : [];
					if (entries.Count > 0)
						list.Add((id, entries));
				}
			return new InstalledPlugins(path, list);
		}

		public List<InstalledEntry> EntriesOf(string id) => Plugins.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Entries ?? [];

		/// <summary>Adds the installation, or replaces the one of the same scope (and project).</summary>
		public void Put(string id, InstalledEntry entry)
		{
			var at = Plugins.FindIndex(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
			if (at < 0)
			{
				Plugins.Add((id, [entry]));
				return;
			}
			var entries = Plugins[at].Entries;
			var same = entries.FindIndex(e => e.Scope == entry.Scope && SameProject(e.ProjectPath, entry.ProjectPath));
			if (same >= 0)
				entries[same] = entry;
			else
				entries.Add(entry);
		}

		/// <summary>Removes the installations <paramref name="match"/> selects; a plugin left with none is removed. Returns what was removed.</summary>
		public List<InstalledEntry> Remove(string id, Func<InstalledEntry, bool> match)
		{
			var at = Plugins.FindIndex(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
			if (at < 0)
				return [];
			var entries = Plugins[at].Entries;
			var removed = entries.Where(match).ToList();
			entries.RemoveAll(e => removed.Contains(e));
			if (entries.Count == 0)
				Plugins.RemoveAt(at);
			return removed;
		}

		public static bool SameProject(string? a, string? b) => a is null && b is null || a is not null && b is not null && Paths.Same(a, b);

		public void Save()
		{
			var plugins = new JsonObject();
			foreach (var (id, entries) in Plugins)
				plugins[id] = new JsonArray([.. entries.Select(e => (JsonNode)e.ToJson())]);
			PluginJson.WriteAtomic(_path, new JsonObject { ["version"] = 2, ["plugins"] = plugins });
		}
	}

	/// <summary>A marketplace in <c>known_marketplaces.json</c>: where it comes from, where its copy is, when it was last fetched.</summary>
	internal sealed record KnownMarketplace(string Name, JsonObject Source, string InstallLocation, string LastUpdated)
	{
		/// <summary>The kind of source: <c>github</c>, <c>git</c>, <c>url</c> or <c>directory</c>.</summary>
		public string Kind => PluginJson.String(Source, "source") ?? "";

		public JsonObject ToJson() => new()
		{
			["source"] = Source.DeepClone(),
			["installLocation"] = InstallLocation,
			["lastUpdated"] = LastUpdated,
		};
	}

	/// <summary><c>known_marketplaces.json</c>: the marketplaces that were added, by name.</summary>
	internal sealed class KnownMarketplaces
	{
		readonly string _path;

		KnownMarketplaces(string path, List<KnownMarketplace> items)
		{
			_path = path;
			Items = items;
		}

		public List<KnownMarketplace> Items { get; }

		public static KnownMarketplaces Read(string path)
		{
			var items = new List<KnownMarketplace>();
			if (PluginJson.ReadObject(path, out _) is { } root)
				foreach (var (name, value) in root)
					if (value is JsonObject o && o["source"] is JsonObject source && PluginJson.String(o, "installLocation") is { Length: > 0 } location)
						items.Add(new KnownMarketplace(name, (JsonObject)source.DeepClone(), location, PluginJson.String(o, "lastUpdated") ?? ""));
			return new KnownMarketplaces(path, items);
		}

		public KnownMarketplace? Find(string name) => Items.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

		public void Put(KnownMarketplace marketplace)
		{
			var at = Items.FindIndex(m => m.Name.Equals(marketplace.Name, StringComparison.OrdinalIgnoreCase));
			if (at >= 0)
				Items[at] = marketplace;
			else
				Items.Add(marketplace);
		}

		public bool Remove(string name) => Items.RemoveAll(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0;

		public void Save()
		{
			var root = new JsonObject();
			foreach (var item in Items)
				root[item.Name] = item.ToJson();
			PluginJson.WriteAtomic(_path, root);
		}
	}
}
