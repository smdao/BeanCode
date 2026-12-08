using BeanCode.Sdk;
using System.Text;
using System.Text.Json.Nodes;

namespace BeanCode.Harness.Skills.Plugins;

/// <summary>
/// The two plugin keys of the settings files, <c>enabledPlugins</c> and <c>extraKnownMarketplaces</c>, in the person's file
/// (<c>~/.beancode/settings.json</c>), the project's (<c>.beancode/settings.json</c>) and the local one (<c>.beancode/settings.local.json</c>).
/// Every other key of a file is left as it is, in its place.
/// </summary>
/// <param name="UserSettings">The person's settings file.</param>
/// <param name="ProjectRoot">The project folder whose <c>.beancode</c> files are the project and local scopes; null when there is none.</param>
internal sealed record PluginSettings(string UserSettings, string? ProjectRoot)
{
	public const string EnabledKey = "enabledPlugins";
	public const string MarketplacesKey = "extraKnownMarketplaces";
	const string LocalFileName = "settings.local.json";

	/// <summary>The settings file of a scope; null for the project and local scopes when there is no project.</summary>
	public string? PathFor(PluginScope scope) => scope switch
	{
		PluginScope.User => UserSettings,
		PluginScope.Project => ProjectRoot is null ? null : Path.Combine(ProjectRoot, ".beancode", "settings.json"),
		_ => ProjectRoot is null ? null : Path.Combine(ProjectRoot, ".beancode", LocalFileName),
	};

	/// <summary>The <c>enabledPlugins</c> values of one scope (true or false by plugin id). A file that cannot be read gives none.</summary>
	public IReadOnlyDictionary<string, bool> Enabled(PluginScope scope)
	{
		var values = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
		if (PathFor(scope) is { } path && PluginJson.ReadObject(path, out _)?[EnabledKey] is JsonObject enabled)
			foreach (var (id, value) in enabled)
				if (value is JsonValue v && v.TryGetValue<bool>(out var on))
					values[id] = on;
		return values;
	}

	/// <summary>The <c>extraKnownMarketplaces</c> of one scope: each marketplace's <c>source</c> object, by name.</summary>
	public IReadOnlyList<(string Name, JsonObject Source)> Marketplaces(PluginScope scope)
	{
		var list = new List<(string, JsonObject)>();
		if (PathFor(scope) is { } path && PluginJson.ReadObject(path, out _)?[MarketplacesKey] is JsonObject declared)
			foreach (var (name, value) in declared)
				if (value is JsonObject o && o["source"] is JsonObject source)
					list.Add((name, (JsonObject)source.DeepClone()));
		return list;
	}

	/// <summary>Sets a plugin's <c>enabledPlugins</c> value in a scope; null removes the key. Returns false when the scope has no file.</summary>
	public bool SetEnabled(PluginScope scope, string id, bool? value) =>
		Edit(scope, root =>
		{
			if (root[EnabledKey] is not JsonObject enabled)
			{
				if (value is null)
					return false;
				root[EnabledKey] = enabled = new JsonObject();
			}
			if (value is { } on)
				enabled[id] = on;
			else if (!enabled.Remove(id))
				return false;
			return true;
		});

	/// <summary>Declares a marketplace in a scope (<c>{"source": …}</c>); null removes it. Returns false when nothing changed or the scope has no file.</summary>
	public bool SetMarketplace(PluginScope scope, string name, JsonObject? source) =>
		Edit(scope, root =>
		{
			if (root[MarketplacesKey] is not JsonObject declared)
			{
				if (source is null)
					return false;
				root[MarketplacesKey] = declared = new JsonObject();
			}
			if (source is not null)
				declared[name] = new JsonObject { ["source"] = source.DeepClone() };
			else if (!declared.Remove(name))
				return false;
			return true;
		});

	/// <summary>Reads the file of a scope, lets <paramref name="change"/> edit it and writes it back when it said it changed something.</summary>
	bool Edit(PluginScope scope, Func<JsonObject, bool> change)
	{
		if (PathFor(scope) is not { } path)
			return false;
		var existed = File.Exists(path);
		var root = PluginJson.ReadObject(path, out var error);
		if (error is not null)
			throw new InvalidOperationException($"{path} is not valid JSON ({error}); fix it first.");
		root ??= new JsonObject();
		if (!change(root))
			return false;
		PluginJson.WriteAtomic(path, root);
		if (!existed && scope == PluginScope.Local && ProjectRoot is not null)
			KeepOutOfGit(ProjectRoot, path);
		return true;
	}

	/// <summary>
	/// Keeps the local settings file out of git: the file's path, relative to the repository, is added to <c>.git/info/exclude</c> once
	/// (a file of this clone only, unlike the team's <c>.gitignore</c>). Outside a git repository nothing is done.
	/// </summary>
	internal static void KeepOutOfGit(string projectRoot, string file)
	{
		try
		{
			for (var dir = Paths.Normal(projectRoot); dir is not null; dir = Path.GetDirectoryName(dir))
			{
				var git = Path.Combine(dir, ".git");
				if (File.Exists(git))
					return; // a worktree or submodule: its exclude file is elsewhere; leave it to the person
				if (!Directory.Exists(git))
					continue;
				var relative = Path.GetRelativePath(dir, Paths.Normal(file)).Replace('\\', '/');
				var line = relative.Contains('/') && !relative.StartsWith(".beancode/", StringComparison.Ordinal) ? "/" + relative : relative;
				var exclude = Path.Combine(git, "info", "exclude");
				var lines = File.Exists(exclude) ? File.ReadAllLines(exclude) : [];
				if (lines.Any(l => l.Trim() == line || l.Trim() == "/" + line))
					return;
				Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
				var text = new StringBuilder();
				if (File.Exists(exclude) && new FileInfo(exclude).Length > 0 && !File.ReadAllText(exclude).EndsWith('\n'))
					text.Append('\n');
				text.Append(line).Append('\n');
				File.AppendAllText(exclude, text.ToString(), new UTF8Encoding(false));
				return;
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
	}
}
