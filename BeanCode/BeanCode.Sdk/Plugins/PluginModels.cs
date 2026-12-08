namespace BeanCode.Sdk;

/// <summary>A marketplace that was added, as <c>beancode plugin marketplace list</c> shows it.</summary>
/// <param name="Kind">Where it comes from: <c>github</c>, <c>git</c>, <c>url</c> or <c>directory</c>.</param>
/// <param name="Source">The repository, URL or folder.</param>
/// <param name="InstallLocation">The folder its <c>.claude-plugin/marketplace.json</c> is read from.</param>
/// <param name="DeclaredIn">The settings files that declare it (<c>extraKnownMarketplaces</c>).</param>
/// <param name="Plugins">What it lists; empty when its file cannot be read.</param>
public sealed record MarketplaceInfo(string Name, string Kind, string Source, string InstallLocation, string? LastUpdated, IReadOnlyList<PluginScope> DeclaredIn,
	IReadOnlyList<MarketplacePluginInfo> Plugins, string? Error = null);

/// <summary>A plugin a marketplace lists.</summary>
/// <param name="SourceKind">How it is fetched: <c>path</c>, <c>github</c>, <c>url</c>, <c>git-subdir</c>, or a kind BeanCode does not support (<c>npm</c>…).</param>
/// <param name="Installable">False when BeanCode cannot fetch its kind of source.</param>
public sealed record MarketplacePluginInfo(string Name, string? Description, string? Version, string SourceKind, bool Installable)
{
	/// <summary>The entry's <c>author</c> (its name); null when there is none.</summary>
	public string? Author { get; init; }

	/// <summary>The entry's <c>homepage</c>; null when there is none.</summary>
	public string? Homepage { get; init; }

	/// <summary>For a <c>github</c> source: its <c>owner/repo</c>.</summary>
	public string? GitHubRepo { get; init; }

	/// <summary>For a <c>url</c> or <c>git-subdir</c> source: the repository's address.</summary>
	public string? RepositoryUrl { get; init; }

	/// <summary>For a <c>git-subdir</c> source: the plugin's folder in the repository; for a path source, that path.</summary>
	public string? RepositoryPath { get; init; }

	/// <summary>The entry itself lists components (<c>commands</c>, <c>agents</c>, <c>skills</c>, <c>hooks</c>, <c>mcpServers</c>…): Claude Code then keeps it apart from the Anthropic Directory's listing.</summary>
	public bool DeclaresComponents { get; init; }
}

/// <summary>One installation of a plugin (one per scope, and per project for the project and local scopes).</summary>
/// <param name="Id"><c>NAME@MARKETPLACE</c>.</param>
/// <param name="Enabled">What the settings say for this project, local first, then project, then the person's; the plugin's default when none says.</param>
/// <param name="McpServers">The names of its MCP servers.</param>
public sealed record InstalledPluginInfo(string Id, string? Version, PluginScope Scope, bool Enabled, string InstallPath, string InstalledAt, string LastUpdated,
	string? ProjectPath, string? GitCommitSha, IReadOnlyList<string> McpServers);

/// <summary>Something a plugin runs on the machine without asking each time: a command hook or an MCP server started as a program. Shown before it is installed.</summary>
/// <param name="Kind"><c>hook</c> or <c>mcp</c>.</param>
/// <param name="Name">The hook's event (and matcher) or the server's name.</param>
/// <param name="Command">The command line.</param>
public sealed record PluginRisk(string Kind, string Name, string Command);

/// <summary>What a plugin brings, for <c>beancode plugin details</c>: its parts, what BeanCode does not run and the problems found.</summary>
public sealed record PluginDetails(string Id, string Name, string? Version, string? Description, string Path, IReadOnlyList<string> Skills, IReadOnlyList<string> Agents,
	IReadOnlyList<string> Hooks, IReadOnlyList<string> McpServers, IReadOnlyList<string> Ignored, IReadOnlyList<string> Warnings)
{
	/// <summary>The skill names without the plugin's prefix (<c>skills/</c>).</summary>
	public IReadOnlyList<string> SkillNames { get; init; } = [];

	/// <summary>The command names without the plugin's prefix (<c>commands/</c>).</summary>
	public IReadOnlyList<string> CommandNames { get; init; } = [];

	/// <summary>The agent names without the plugin's prefix.</summary>
	public IReadOnlyList<string> AgentNames { get; init; } = [];

	/// <summary>The hook events its command hooks run on, once each, in order.</summary>
	public IReadOnlyList<string> HookEvents { get; init; } = [];

	/// <summary>The MCP server names as the plugin calls them.</summary>
	public IReadOnlyList<string> McpServerNames { get; init; } = [];

	/// <summary>Its language servers; BeanCode does not run them.</summary>
	public IReadOnlyList<string> LspServers { get; init; } = [];

	public string? Author { get; init; }

	public string? Homepage { get; init; }
}

/// <summary>Something wrong with a marketplace or an installed plugin, for the Errors tab of the plugin screen.</summary>
/// <param name="Kind"><c>marketplace</c> or <c>plugin</c>.</param>
/// <param name="Name">The marketplace's name, or the plugin's id (<c>NAME@MARKETPLACE</c>).</param>
/// <param name="Scope">For a plugin: the scope it is installed in.</param>
/// <param name="Hint">What to do about it, when there is something to say.</param>
public sealed record PluginError(string Kind, string Name, string? Scope, string Message, string? Hint = null);

/// <summary>The result of <c>beancode plugin validate</c>: the errors (which make it fail) and the warnings.</summary>
/// <param name="Kind"><c>plugin</c> or <c>marketplace</c>.</param>
public sealed record PluginValidation(string Path, string Kind, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
	public bool Ok => Errors.Count == 0;
}

/// <summary>One skill of the Stats tab of the plugin screen (Claude Code's skill usage report).</summary>
/// <param name="Source"><c>userSettings</c>, <c>projectSettings</c> or the plugin's name.</param>
/// <param name="Plugin">The plugin it comes from (<c>NAME@MARKETPLACE</c>); null for the person's and the project's skills.</param>
/// <param name="ListingTokens">What its line in the model's list of skills costs, at 4 characters a token; null when the model is not told about it.</param>
/// <param name="WeekTokens">The tokens of the prompts it ran in over the last 7 days on this machine; null when none.</param>
/// <param name="DaysSinceUse">Whole days since it last ran; null when it never did.</param>
public sealed record SkillStat(string Name, string Source, string? Plugin, int? ListingTokens, long? WeekTokens, int Uses, int? DaysSinceUse);

/// <summary>An installed plugin (the person's scope) whose skills and commands did not run for 14 days and 10 sessions.</summary>
public sealed record UnusedPlugin(string Id, string Name, int DaysSinceLastUse);

/// <summary>The Stats tab of the plugin screen: the skills loaded, and the plugins not used recently.</summary>
public sealed record SkillStatsReport(IReadOnlyList<SkillStat> Skills, IReadOnlyList<UnusedPlugin> UnusedPlugins);
