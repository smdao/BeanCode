using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace BeanCode.Harness.Skills.Plugins;

/// <summary>A plugin's <c>.claude-plugin/plugin.json</c>, the format of Claude Code. A plugin folder without one takes its name from the folder.</summary>
/// <param name="Raw">The whole file, for the keys that name component paths.</param>
/// <param name="HasFile">False when the folder has no <c>plugin.json</c>.</param>
internal sealed record PluginManifest(string Name, string? Version, string? Description, bool DefaultEnabled, JsonObject Raw, bool HasFile)
{
	public const string Folder = ".claude-plugin";
	public const string FileName = "plugin.json";

	/// <summary>The manifest file of a plugin folder.</summary>
	public static string PathIn(string root) => Path.Combine(root, Folder, FileName);

	/// <summary>Reads the manifest of a plugin folder. Null with <paramref name="error"/> when the file is not valid JSON or its name is missing or not allowed.</summary>
	public static PluginManifest? Read(string root, out string? error)
	{
		var path = PathIn(root);
		var raw = PluginJson.ReadObject(path, out error);
		if (error is not null)
		{
			error = $"{path} is not valid JSON: {error}";
			return null;
		}
		if (raw is null)
		{
			var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
			if (NameProblem(folder) is { } folderProblem)
			{
				error = $"{root} has no {Folder}/{FileName} and its folder name cannot be a plugin name: {folderProblem}";
				return null;
			}
			return new PluginManifest(folder, null, null, true, new JsonObject(), false);
		}
		if (PluginJson.String(raw, "name") is not { } name)
		{
			error = $"{path} has no \"name\"";
			return null;
		}
		if (NameProblem(name) is { } problem)
		{
			error = $"{path}: {problem}";
			return null;
		}
		return new PluginManifest(name.Trim(), PluginJson.String(raw, "version")?.Trim() is { Length: > 0 } v ? v : null,
			PluginJson.String(raw, "description"), PluginJson.Bool(raw, "defaultEnabled") ?? true, raw, true);
	}

	/// <summary>Why a name cannot name a plugin or a marketplace (Claude Code's rules); null when it can.</summary>
	public static string? NameProblem(string? name)
	{
		if (string.IsNullOrWhiteSpace(name))
			return "the name cannot be empty";
		if (name.Any(char.IsWhiteSpace))
			return "the name cannot contain spaces; use kebab-case (e.g. \"my-plugin\")";
		foreach (var rune in name.EnumerateRunes())
		{
			var category = Rune.GetUnicodeCategory(rune);
			if (Rune.IsControl(rune) || category is UnicodeCategory.Format)
				return "the name cannot contain control or bidirectional-formatting characters";
		}
		if (name.IndexOfAny(['/', '\\', '@', ':']) >= 0 || name is "." or "..")
			return "the name cannot contain /, \\, @ or :";
		return null;
	}
}

/// <summary>One plugin in a marketplace's list.</summary>
/// <param name="Source">The <c>source</c> value: a relative path (a string) or an object such as <c>{"source": "url", "url": …}</c>.</param>
internal sealed record MarketplaceEntry(string Name, JsonNode? Source, string? Description, string? Version, JsonObject Raw)
{
	/// <summary>The kind of source: <c>path</c> for a relative path, else the object's <c>source</c> value (<c>github</c>, <c>url</c>, <c>git-subdir</c>, <c>npm</c>…).</summary>
	public string SourceKind => Source switch
	{
		JsonValue v when v.TryGetValue<string>(out _) => "path",
		JsonObject o => PluginJson.String(o, "source") ?? "unknown",
		_ => "unknown",
	};

	/// <summary>The kinds of source BeanCode can install.</summary>
	public static readonly IReadOnlyList<string> SupportedKinds = ["path", "github", "url", "git-subdir"];

	public bool Supported => SupportedKinds.Contains(SourceKind);
}

/// <summary>A marketplace's <c>.claude-plugin/marketplace.json</c>: its name and the plugins it lists. BeanCode only reads it.</summary>
/// <param name="PluginRoot"><c>metadata.pluginRoot</c>: the folder a plain plugin name in <c>source</c> is relative to.</param>
internal sealed record MarketplaceManifest(string Name, string? Description, string? PluginRoot, IReadOnlyList<MarketplaceEntry> Plugins)
{
	public const string FileName = "marketplace.json";

	public static string PathIn(string root) => Path.Combine(root, PluginManifest.Folder, FileName);

	/// <summary>Reads the marketplace in a folder. Null with <paramref name="error"/> when there is none or it is not valid.</summary>
	public static MarketplaceManifest? Read(string root, out string? error)
	{
		var path = PathIn(root);
		var raw = PluginJson.ReadObject(path, out error);
		if (error is not null)
		{
			error = $"{path} is not valid JSON: {error}";
			return null;
		}
		if (raw is null)
		{
			error = $"no {PluginManifest.Folder}/{FileName} in {root}";
			return null;
		}
		return Parse(raw, path, out error);
	}

	public static MarketplaceManifest? Parse(JsonObject raw, string where, out string? error)
	{
		error = null;
		if (PluginJson.String(raw, "name") is not { } name)
		{
			error = $"{where} has no \"name\"";
			return null;
		}
		if (PluginManifest.NameProblem(name) is { } problem)
		{
			error = $"{where}: the marketplace {problem}";
			return null;
		}
		if (raw["plugins"] is not JsonArray plugins)
		{
			error = $"{where} has no \"plugins\" list";
			return null;
		}
		var entries = new List<MarketplaceEntry>();
		foreach (var item in plugins)
			if (item is JsonObject o && PluginJson.String(o, "name") is { Length: > 0 } pluginName)
				entries.Add(new MarketplaceEntry(pluginName.Trim(), o["source"]?.DeepClone(), PluginJson.String(o, "description"), PluginJson.String(o, "version"), o));
		var metadata = raw["metadata"] as JsonObject;
		return new MarketplaceManifest(name.Trim(), PluginJson.String(raw, "description") ?? PluginJson.String(metadata, "description"), PluginJson.String(metadata, "pluginRoot"), entries);
	}

	public MarketplaceEntry? Find(string plugin) => Plugins.FirstOrDefault(p => p.Name.Equals(plugin, StringComparison.OrdinalIgnoreCase));
}
