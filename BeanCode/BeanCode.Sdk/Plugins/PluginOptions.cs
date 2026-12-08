namespace BeanCode.Sdk;

/// <summary>
/// Where a host's agent finds plugins (<see cref="AgentClientOptions.Plugins"/>): the installed ones in a plugins folder laid out like Claude Code's
/// <c>~/.claude/plugins</c>, turned on by the <c>enabledPlugins</c> of the settings files, and the folders given for one session. With none set
/// (null) the agent has no plugins.
/// </summary>
public sealed record PluginOptions
{
	/// <summary>The plugins folder (normally <c>~/.beancode/plugins</c>). Null: no installed plugins, only <see cref="PluginDirs"/>.</summary>
	public string? Folder { get; init; }

	/// <summary>The person's settings file (normally <c>~/.beancode/settings.json</c>), whose <c>enabledPlugins</c> turns plugins on or off.</summary>
	public string? UserSettingsPath { get; init; }

	/// <summary>
	/// The project and local scopes count: plugins installed for this project and the <c>enabledPlugins</c> of <c>.beancode/settings.json</c> and
	/// <c>.beancode/settings.local.json</c>. They are repository content, so a host turns this on only for a folder the person trusts.
	/// </summary>
	public bool ProjectScopes { get; init; }

	/// <summary>Plugin folders for this session only (<c>--plugin-dir</c>): a plugin folder, or a folder of plugin folders. Nothing is installed.</summary>
	public IReadOnlyList<string> PluginDirs { get; init; } = [];

	/// <summary>True (<c>BEANCODE_DISABLE_PLUGINS=1</c>): no installed plugin is loaded; <see cref="PluginDirs"/> still are.</summary>
	public bool InstalledPluginsOff { get; init; }
}

/// <summary>A plugin that is on in a session, as <c>/plugin</c> and the <c>plugins</c> of the stream-json init message show it.</summary>
/// <param name="Name">The plugin's name, the prefix of its skills and agents.</param>
/// <param name="Source">Its id: <c>NAME@MARKETPLACE</c>, or <c>NAME@inline</c> for a <c>--plugin-dir</c> plugin.</param>
/// <param name="Path">Its folder.</param>
/// <param name="Version">Its version; null when it has none.</param>
/// <param name="Scope"><c>user</c>, <c>project</c>, <c>local</c> or <c>inline</c>.</param>
public sealed record PluginInfo(string Name, string Source, string Path, string? Version, string Scope);
