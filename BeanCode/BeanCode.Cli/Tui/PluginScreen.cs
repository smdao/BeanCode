using System.Collections.Concurrent;
using System.Globalization;
using BeanCode.Sdk;

namespace BeanCode.Cli.Tui;

/// <summary>What the plugin screen did, for the interface to finish when it closes (REQ-003, 3.8).</summary>
/// <param name="Installed">Plugins installed from the screen: they are on at once ("✓ Installed …").</param>
/// <param name="Changed">Something else changed (turned off or on, uninstalled, a marketplace removed…): <c>/reload-plugins</c> runs when the screen closes.</param>
/// <param name="MarkedForUpdate">Plugins marked "Mark for update": they are updated when the screen closes.</param>
internal sealed record PluginScreenResult(IReadOnlyList<string> Installed, bool Changed, IReadOnlyList<string> MarkedForUpdate);

/// <summary>
/// <c>/plugin</c>: Claude Code's plugin screen, line for line (REQ-003, 3.8): the tabs Discover, Installed, Built-in, Marketplaces and Errors,
/// a search box, the marketplace filter, the detail pages of a plugin and a marketplace, the form that adds a marketplace and the question that
/// uninstalls a plugin with an error. What it changes goes through <see cref="PluginManager"/>; long work (git) runs off the interface thread.
/// </summary>
internal sealed class PluginScreen : Dialog
{
	// Claude Code's theme colors: suggestion, inactive, warning, success and error (dark or light, as the theme is).
	static Rgb Accent => Theme.Suggestion;
	static Rgb Gray => Theme.Secondary;
	static Rgb Yellow => Theme.Warning;
	static Rgb Green => Theme.Success;
	static Rgb Red => Theme.Error;

	const string RiskWarning = "Plugins can run code on your computer, with access to your files and shell. Make sure you trust a plugin before installing, updating, or using it. "
		+ "BeanCode does not control what MCP servers, files, or other software are included in plugins and cannot verify that they will work as intended or that they won't change. "
		+ "See each plugin's homepage for more information.";

	enum Tab { Discover, Installed, BuiltIn, Marketplaces, Errors, Stats }
	enum View { List, DiscoverDetail, InstalledDetail, BuiltInDetail, MarketplaceDetail, AddMarketplace, ConfirmUninstall }

	static readonly string[] TabNames = ["Discover", "Installed", "Built-in", "Marketplaces", "Errors", "Stats"];

	readonly PluginManager _manager;
	readonly Func<IReadOnlyList<Skill>> _builtIns;
	readonly Action _redraw;
	readonly Func<int> _height;
	readonly Action<string> _openUrl;
	readonly TaskCompletionSource<PluginScreenResult> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
	readonly ConcurrentQueue<Action> _pending = new();

	Tab _tab;
	View _view = View.List;
	readonly int[] _selected = new int[6];
	readonly string[] _search = ["", "", "", "", "", ""];
	bool _typing;
	int _filter;
	readonly List<string> _checked = [];
	// Plugins and MCP servers turned on or off while the screen is open stay where they were (as Claude Code keeps them) until it closes.
	readonly HashSet<string> _toggled = new(StringComparer.OrdinalIgnoreCase);
	bool _showDisabled;
	string? _status;
	bool _statusError;
	string? _busy;
	bool _changed;
	readonly List<string> _installed = [];
	readonly List<string> _marked = [];
	int _option;
	object? _subject;
	readonly PromptEditor _source = new();
	string? _formError;

	List<MarketplaceInfo> _marketplaces = [];
	List<InstalledPluginInfo> _installedPlugins = [];
	List<PluginError> _errors = [];
	readonly Dictionary<string, PluginDetails?> _details = new(StringComparer.OrdinalIgnoreCase);

	/// <param name="builtIns">BeanCode's built-in skills, shown in the Built-in tab (D27).</param>
	/// <param name="redraw">Asks the interface to draw again (work that ran off the interface thread finished).</param>
	/// <param name="height">The terminal's height in rows, for how much of a list fits.</param>
	/// <param name="openUrl">Opens a homepage in the person's browser.</param>
	/// <param name="stats">The Stats tab's report; null shows no skills.</param>
	/// <param name="directory">Reads a page of the Anthropic Directory; null leaves it out (tests, no network).</param>
	public PluginScreen(PluginManager manager, Func<IReadOnlyList<Skill>> builtIns, Action redraw, Func<int> height, Action<string> openUrl,
		Func<SkillStatsReport>? stats = null, Func<CancellationToken, Task<IReadOnlyList<DirectoryListing>>>? directory = null)
	{
		_manager = manager;
		_builtIns = builtIns;
		_redraw = redraw;
		_height = height;
		_openUrl = openUrl;
		_stats = stats;
		_directory = directory;
		Reload();
		LoadDirectory();
	}

	readonly Func<SkillStatsReport>? _stats;
	readonly Func<CancellationToken, Task<IReadOnlyList<DirectoryListing>>>? _directory;
	readonly List<DirectoryListing> _listings = [];
	bool _listingsLoading, _listingsStarted;
	string? _directoryError;
	int _statsScroll;

	/// <summary>Reads the Anthropic Directory off the interface thread when the screen opens (from its cache when it is recent, as Claude Code does).</summary>
	void LoadDirectory()
	{
		if (_directory is null || _listingsLoading || _listingsStarted)
			return;
		_listingsLoading = true;
		_ = Task.Run(async () =>
		{
			try
			{
				var read = await _directory(CancellationToken.None).ConfigureAwait(false);
				_pending.Enqueue(() =>
				{
					_listingsLoading = false;
					_listingsStarted = true;
					_directoryError = null;
					_listings.AddRange(read);
				});
			}
			catch (Exception e) when (e is PluginException or HttpRequestException or TaskCanceledException or IOException)
			{
				_pending.Enqueue(() =>
				{
					_listingsLoading = false;
					_listingsStarted = true;
					_directoryError = e.Message;
				});
			}
			_redraw();
		});
	}

	bool DirectoryOn => _directory is not null;

	public Task<PluginScreenResult> Answer => _answer.Task;

	public override bool Done => _answer.Task.IsCompleted;

	public override void Cancel() => Close();

	void Close() => _answer.TrySetResult(new PluginScreenResult([.. _installed], _changed || _marked.Count > 0, [.. _marked]));

	// ---------------------------------------------------------------- data

	void Reload()
	{
		_marketplaces = [.. _manager.ListMarketplaces().OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
		_installedPlugins = [.. _manager.List()];
		_errors = [.. _manager.Errors()];
		_details.Clear();
	}

	PluginDetails? Details(string id)
	{
		if (!_details.TryGetValue(id, out var details))
		{
			try
			{
				details = _manager.Details(id);
			}
			catch (Exception e) when (e is PluginException or IOException or UnauthorizedAccessException)
			{
				details = null;
			}
			_details[id] = details;
		}
		return details;
	}

	PluginDetails? Preview(string id)
	{
		var key = "preview:" + id;
		if (!_details.TryGetValue(key, out var details))
			_details[key] = details = _manager.Preview(id);
		return details;
	}

	/// <param name="Listing">For a plugin of the Anthropic Directory: its listing.</param>
	/// <param name="AlsoListedIn">The added marketplaces that list the same plugin (Claude Code's "Also listed in").</param>
	sealed record DiscoverItem(string Id, string Marketplace, MarketplacePluginInfo Info, DirectoryListing? Listing = null, IReadOnlyList<string>? AlsoListedIn = null, IReadOnlyList<string>? OtherIds = null);

	/// <summary>"owner/repo" of a GitHub address; host and path of another.</summary>
	static string RepoOf(string url)
	{
		var trimmed = url.Trim().TrimEnd('/');
		if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
			trimmed = trimmed[..^4];
		return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
			? uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ? uri.AbsolutePath.Trim('/') : uri.Host + uri.AbsolutePath.TrimEnd('/')
			: trimmed;
	}

	/// <summary>
	/// The plugins that are not installed here, by name (D26): the Anthropic Directory's (a plugin an added marketplace also lists shows once, as
	/// the directory's, "Also listed in" that marketplace), then every added marketplace's.
	/// </summary>
	List<DiscoverItem> Available()
	{
		// As Claude Code merges them: a marketplace's plugin whose source is the same repository and folder as a directory listing shows once,
		// as the listing, "Also listed in" that marketplace.
		var byKey = new Dictionary<string, List<(MarketplaceInfo Marketplace, MarketplacePluginInfo Plugin)>>(StringComparer.OrdinalIgnoreCase);
		foreach (var m in _marketplaces.Where(m => AnthropicMarketplaces.Contains(m.Name)))
			foreach (var p in m.Plugins)
				// Claude Code does not merge an official marketplace's path plugin whose entry lists its own components.
				if (!(p.SourceKind == "path" && p.DeclaresComponents) && SourceKey(m, p) is { } key)
				{
					if (!byKey.TryGetValue(key, out var list))
						byKey[key] = list = [];
					list.Add((m, p));
				}
		var items = new List<DiscoverItem>();
		var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var listing in _listings)
		{
			var also = listing.Reviewed ? byKey.GetValueOrDefault(Key(listing.RepositoryUrl, listing.Path)) ?? [] : [];
			foreach (var (m, p) in also)
				merged.Add(p.Name + "@" + m.Name);
			var listed = also.Select(a => a.Plugin).FirstOrDefault();
			var info = new MarketplacePluginInfo(listing.Name, listing.Summary ?? listing.Description ?? listed?.Description, listing.Version ?? listed?.Version, "git-subdir", true)
			{
				Author = listing.Publisher ?? listed?.Author,
				Homepage = listing.Homepage ?? listed?.Homepage,
				RepositoryUrl = listing.RepositoryUrl,
				RepositoryPath = listing.Path,
			};
			items.Add(new DiscoverItem(listing.PluginId, PluginDirectory.MarketplaceName, info, listing, [.. also.Select(a => a.Marketplace.Name).Distinct(StringComparer.OrdinalIgnoreCase)],
				[.. also.Select(a => a.Plugin.Name + "@" + a.Marketplace.Name)]));
		}
		// The directory's in its own order (most used first), then the other marketplaces' by name.
		items.AddRange(_marketplaces.SelectMany(m => m.Plugins.Select(p => new DiscoverItem(p.Name + "@" + m.Name, m.Name, p))).Where(i => !merged.Contains(i.Id))
			.OrderBy(i => i.Info.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Marketplace, StringComparer.OrdinalIgnoreCase));
		bool Installed(DiscoverItem i) => _installedPlugins.Any(p => p.Id.Equals(i.Id, StringComparison.OrdinalIgnoreCase)
			|| (i.OtherIds ?? []).Any(id => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
		return [.. items.Where(i => !Installed(i))];
	}

	/// <summary>Anthropic's marketplaces, as Claude Code names them: only their plugins are merged with the directory's listings.</summary>
	static readonly HashSet<string> AnthropicMarketplaces = new(StringComparer.OrdinalIgnoreCase)
	{
		"claude-code-marketplace", "claude-code-plugins", "claude-plugins-official", "anthropic-marketplace", "anthropic-plugins", "agent-skills",
		"anthropic-agent-skills", "life-sciences", "knowledge-work-plugins", "claude-for-legal", "claude-for-financial-services",
		"financial-services-plugins", "first-party-plugins", "claude-tag-plugins",
	};

	/// <summary>"host/owner/repo#folder", the key Claude Code compares sources by; null for a source that names no repository.</summary>
	static string? SourceKey(MarketplaceInfo marketplace, MarketplacePluginInfo plugin) => plugin.SourceKind switch
	{
		"path" => Key(marketplace.Kind == "github" ? "https://github.com/" + marketplace.Source : marketplace.Source, plugin.RepositoryPath),
		"github" when plugin.GitHubRepo is { } repo => Key("https://github.com/" + repo, null),
		"url" or "git-subdir" when plugin.RepositoryUrl is { } url => Key(url, plugin.RepositoryPath),
		_ => null,
	};

	static string Key(string url, string? path)
	{
		var repo = RepoOf(url);
		var host = repo.Contains('.') && repo.IndexOf('.') < repo.IndexOf('/') ? "" : "github.com/";
		var folder = (path ?? "").Trim().TrimStart('.').Trim('/');
		return (host + repo).ToLowerInvariant() + "#" + folder;
	}

	/// <summary>The filter choices after "All": the Anthropic Directory (when it is read) and every added marketplace.</summary>
	List<string> FilterNames() => [.. (DirectoryOn ? new[] { PluginDirectory.MarketplaceName } : []), .. _marketplaces.Select(m => m.Name)];

	static string? GitHubRepo(DiscoverItem item) => item.Info.GitHubRepo;

	/// <summary>The repository page of a <c>url</c> or <c>git-subdir</c> source, as Claude Code opens it ("owner/repo" is GitHub's).</summary>
	static string? RepositoryUrl(DiscoverItem item)
	{
		if (item.Info.RepositoryUrl is not { } url)
			return null;
		url = url.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? url[..^4] : url;
		if (System.Text.RegularExpressions.Regex.IsMatch(url, @"^[\w.-]+/[\w.-]+$"))
			return "https://github.com/" + url;
		return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? url : null;
	}

	/// <summary>"Repository: owner/repo (path)", as Claude Code writes it for a plugin of the Anthropic Directory.</summary>
	static string? RepositoryText(DiscoverItem item)
	{
		if ((item.Info.RepositoryUrl ?? item.Info.GitHubRepo) is not { } url)
			return null;
		var repo = RepoOf(url).TrimEnd('/');
		return item.Info.RepositoryPath is { Length: > 0 } path ? $"{repo} ({path.Trim('/')})" : repo;
	}

	static bool InMarketplace(DiscoverItem item, string marketplace) =>
		item.Marketplace.Equals(marketplace, StringComparison.OrdinalIgnoreCase) || (item.AlsoListedIn ?? []).Contains(marketplace, StringComparer.OrdinalIgnoreCase);

	static string MarketplaceLabel(string name) => PluginDirectory.IsDirectory(name) ? PluginDirectory.DisplayName : name;

	List<DiscoverItem> DiscoverItems()
	{
		var items = Available();
		var names = FilterNames();
		if (_filter > 0 && _filter <= names.Count)
			items = [.. items.Where(i => InMarketplace(i, names[_filter - 1]))];
		return [.. items.Where(i => Matches(_search[0], i.Info.Name, i.Info.Description))];
	}

	static bool Matches(string search, params string?[] texts) =>
		search.Length == 0 || texts.Any(t => t?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);

	enum RowKind { Header, Plugin, Mcp, BuiltInLink, ToggleDisabled, Skill, AddMarketplace, Marketplace, Error, Directory }

	sealed record Row(RowKind Kind, string Text = "", InstalledPluginInfo? Plugin = null, string? Server = null, bool On = true, Skill? Skill = null, MarketplaceInfo? Marketplace = null, PluginError? Error = null)
	{
		public bool Selectable => Kind != RowKind.Header;
	}

	int ErrorCount(string id) => _errors.Count(e => e.Kind == "plugin" && e.Name.Equals(id, StringComparison.OrdinalIgnoreCase));

	static string NameOf(string id) => id.Contains('@') ? id[..id.LastIndexOf('@')] : id;

	static string MarketplaceOf(string id) => id.Contains('@') ? id[(id.LastIndexOf('@') + 1)..] : "";

	/// <summary>The Installed tab: groups "Needs attention", "Favorites", "User", "Project", "Local", then the built-in link and the disabled ones.</summary>
	List<Row> InstalledRows()
	{
		var rows = new List<Row>();
		var search = _search[1];
		string Key(InstalledPluginInfo p) => p.Id + "|" + p.Scope;
		var enabled = _installedPlugins.Where(p => p.Enabled || _toggled.Contains(Key(p))).ToList();
		var disabled = _installedPlugins.Where(p => !p.Enabled && !_toggled.Contains(Key(p))).ToList();
		var favorites = new HashSet<string>(enabled.Where(p => _manager.IsFavorite(p.Id)).Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
		var attention = enabled.Where(p => ErrorCount(p.Id) > 0).ToList();
		var disabledServers = new List<(InstalledPluginInfo Plugin, string Server)>();

		void Group(string title, IEnumerable<InstalledPluginInfo> plugins, bool on)
		{
			var list = plugins.Where(p => Matches(search, NameOf(p.Id), Details(p.Id)?.Description)).ToList();
			if (list.Count == 0)
				return;
			rows.Add(new Row(RowKind.Header, title));
			foreach (var plugin in list)
			{
				rows.Add(new Row(RowKind.Plugin, NameOf(plugin.Id), plugin, On: on && plugin.Enabled));
				if (!on || !plugin.Enabled)
					continue;
				foreach (var server in plugin.McpServers)
				{
					var serverOff = _manager.IsMcpServerDisabled(NameOf(plugin.Id), server);
					if (serverOff && !_toggled.Contains(plugin.Id + "|mcp|" + server))
						disabledServers.Add((plugin, server));
					else
						rows.Add(new Row(RowKind.Mcp, server, plugin, server, On: !serverOff));
				}
			}
		}

		Group("Needs attention", attention, true);
		Group("Favorites", enabled.Where(p => favorites.Contains(p.Id) && !attention.Contains(p)), true);
		foreach (var scope in new[] { PluginScope.User, PluginScope.Project, PluginScope.Local })
			Group(scope.ToString(), enabled.Where(p => p.Scope == scope && !favorites.Contains(p.Id) && !attention.Contains(p)), true);
		var builtIns = _builtIns();
		if (search.Length == 0 && builtIns.Count > 0)
			rows.Add(new Row(RowKind.BuiltInLink, $"All {builtIns.Count} built-in plugins →"));
		// Claude Code counts the ones turned off while the screen is open too, though they stay in their place.
		var offCount = disabled.Count + disabledServers.Count + rows.Count(r => r.Kind is RowKind.Plugin or RowKind.Mcp && !r.On);
		if (search.Length == 0 && offCount > 0)
		{
			rows.Add(new Row(RowKind.ToggleDisabled, $"{(_showDisabled ? "Hide" : "Show")} disabled ({offCount})"));
			if (_showDisabled)
			{
				foreach (var (plugin, server) in disabledServers)
					rows.Add(new Row(RowKind.Mcp, server, plugin, server, On: false));
				foreach (var scope in new[] { PluginScope.User, PluginScope.Project, PluginScope.Local })
					Group(scope.ToString(), disabled.Where(p => p.Scope == scope), false);
			}
		}
		else if (search.Length > 0)
			Group("Disabled", disabled, false);
		return rows;
	}

	List<Row> BuiltInRows()
	{
		var skills = _builtIns().Where(s => Matches(_search[2], s.Name, s.Description)).ToList();
		return skills.Count == 0 ? [] : [new Row(RowKind.Header, "Skills"), .. skills.Select(s => new Row(RowKind.Skill, s.Name, Skill: s))];
	}

	List<Row> MarketplaceRows() =>
		[new Row(RowKind.AddMarketplace, "Add marketplace"), .. (DirectoryOn ? new[] { new Row(RowKind.Directory, PluginDirectory.DisplayName) } : []),
			.. _marketplaces.Select(m => new Row(RowKind.Marketplace, m.Name, Marketplace: m))];

	/// <summary>The errors: the Anthropic Directory's first when it could not be read, then the marketplaces' and the plugins'.</summary>
	List<PluginError> AllErrors() =>
		[.. (_directoryError is { } error ? new[] { new PluginError("marketplace", PluginDirectory.DisplayName, null, $"{PluginDirectory.DisplayName} is unavailable: {error}",
			"Reopen /plugin later to try again. Enter opens it in Marketplaces, where you can update it now or turn it off.") } : []), .. _errors];

	List<Row> ErrorRows() => [.. AllErrors().Select(e => new Row(RowKind.Error, e.Name, Error: e))];

	List<Row> Rows() => _tab switch
	{
		Tab.Installed => InstalledRows(),
		Tab.BuiltIn => BuiltInRows(),
		Tab.Marketplaces => MarketplaceRows(),
		Tab.Errors => ErrorRows(),
		_ => [],
	};

	int Count() => _tab == Tab.Discover ? DiscoverItems().Count : _tab == Tab.Stats ? 0 : Rows().Count;


	/// <summary>Keeps the selection on a row that can be selected, inside the list.</summary>
	void Clamp()
	{
		var count = Count();
		var i = (int)_tab;
		if (count == 0)
		{
			_selected[i] = 0;
			return;
		}
		_selected[i] = Math.Clamp(_selected[i], 0, count - 1);
		if (_tab != Tab.Discover)
		{
			var rows = Rows();
			if (!rows[_selected[i]].Selectable)
				_selected[i] = rows.FindIndex(_selected[i], r => r.Selectable) is var next and >= 0 ? next : rows.FindLastIndex(r => r.Selectable);
			_selected[i] = Math.Max(0, _selected[i]);
		}
	}

	int First() => _tab == Tab.Discover ? 0 : Math.Max(0, Rows().FindIndex(r => r.Selectable));

	int Last() => _tab == Tab.Discover ? DiscoverItems().Count - 1 : Rows().FindLastIndex(r => r.Selectable);

	void Move(int step)
	{
		if (_tab == Tab.Stats)
		{
			_statsScroll = Math.Max(0, _statsScroll + step);
			return;
		}
		var i = (int)_tab;
		var rows = _tab == Tab.Discover ? null : Rows();
		var count = rows?.Count ?? DiscoverItems().Count;
		var next = _selected[i] + step;
		while (next >= 0 && next < count && rows is not null && !rows[next].Selectable)
			next += step;
		if (next >= 0 && next < count)
			_selected[i] = next;
	}

	bool HasSearch => _tab is Tab.Discover or Tab.Installed or Tab.BuiltIn;

	// ---------------------------------------------------------------- keys

	public override void Handle(Key key)
	{
		Drain();
		if (Done || _busy is not null)
			return;
		switch (_view)
		{
			case View.List:
				HandleList(key);
				break;
			case View.AddMarketplace:
				HandleForm(key);
				break;
			default:
				HandleDetail(key);
				break;
		}
		Clamp();
	}

	void SwitchTab(int step)
	{
		_tab = (Tab)(((int)_tab + step + TabNames.Length) % TabNames.Length);
		_statsScroll = 0;
		_view = View.List;
		_typing = false;
		_status = null;
	}

	void HandleList(Key key)
	{
		var i = (int)_tab;
		if (_typing)
		{
			switch (key.Kind)
			{
				case KeyKind.Escape:
					_search[i] = "";
					_typing = false;
					_selected[i] = First();
					return;
				case KeyKind.Down or KeyKind.Enter:
					_typing = false;
					_selected[i] = First();
					return;
				case KeyKind.Backspace:
					if (_search[i].Length > 0)
						_search[i] = _search[i][..^1];
					_selected[i] = First();
					return;
				case KeyKind.Char or KeyKind.Paste:
					_search[i] += key.Text.ReplaceLineEndings(" ");
					_selected[i] = First();
					return;
				case KeyKind.Left or KeyKind.Right:
					SwitchTab(key.Kind == KeyKind.Left ? -1 : 1);
					return;
			}
			return;
		}
		switch (key.Kind)
		{
			case KeyKind.Escape:
				Close();
				return;
			case KeyKind.Left:
				SwitchTab(-1);
				return;
			case KeyKind.Right or KeyKind.Tab:
				SwitchTab(1);
				return;
			case KeyKind.Up:
				if (_selected[i] <= First() && HasSearch)
					_typing = true;
				else
					Move(-1);
				return;
			case KeyKind.Down:
				Move(1);
				return;
			case KeyKind.PageDown:
				for (var n = 0; n < 5; n++)
					Move(1);
				return;
			case KeyKind.PageUp:
				for (var n = 0; n < 5; n++)
					Move(-1);
				return;
			case KeyKind.CtrlS when _tab == Tab.Discover:
				_filter = (_filter + 1) % (FilterNames().Count + 1);
				_selected[i] = 0;
				return;
			case KeyKind.Enter:
				Select();
				return;
			case KeyKind.Char when key.Text == "/" && HasSearch:
				_typing = true;
				return;
			case KeyKind.Char when key.Text == " ":
				Toggle();
				return;
			case KeyKind.Char when key.Text == "i" && _tab == Tab.Discover && _checked.Count > 0:
				InstallChecked();
				return;
			case KeyKind.Char when key.Text == "f" && _tab == Tab.Installed:
				Favorite();
				return;
		}
	}

	void Toggle()
	{
		var i = (int)_tab;
		if (_tab == Tab.Discover)
		{
			var items = DiscoverItems();
			if (items.Count == 0)
				return;
			var id = items[_selected[i]].Id;
			if (!_checked.Remove(id))
				_checked.Add(id);
			return;
		}
		var rows = Rows();
		if (rows.Count == 0)
			return;
		var row = rows[_selected[i]];
		switch (row.Kind)
		{
			case RowKind.Plugin:
				SetEnabled(row.Plugin!, !row.On);
				break;
			case RowKind.Mcp:
				_toggled.Add(row.Plugin!.Id + "|mcp|" + row.Server);
				Run(() => _manager.SetMcpServerEnabled(NameOf(row.Plugin!.Id), row.Server!, !row.On), () =>
				{
					_changed = true;
					Status($"Turned {(row.On ? "off" : "on")} {row.Server}. Applies when you close this menu.");
				});
				break;
			case RowKind.Skill:
				Status("Built-in skills are always on.", error: true);
				break;
		}
	}

	void SetEnabled(InstalledPluginInfo plugin, bool on)
	{
		_toggled.Add(plugin.Id + "|" + plugin.Scope);
		Run(() => _manager.SetEnabled(plugin.Id, on, plugin.Scope), () =>
		{
			_changed = true;
			Status($"Turned {(on ? "on" : "off")} {NameOf(plugin.Id)}. Applies when you close this menu.");
		});
	}

	void Favorite()
	{
		var rows = Rows();
		if (rows.Count == 0 || rows[_selected[1]] is not { Kind: RowKind.Plugin, Plugin: { } plugin })
			return;
		var favorite = !_manager.IsFavorite(plugin.Id);
		_manager.SetFavorite(plugin.Id, favorite);
		Status(favorite ? $"Added {NameOf(plugin.Id)} to favorites." : $"Removed {NameOf(plugin.Id)} from favorites.");
	}

	void Select()
	{
		var i = (int)_tab;
		_option = 0;
		_status = null;
		if (_tab == Tab.Discover)
		{
			var items = DiscoverItems();
			if (items.Count == 0)
				return;
			_subject = items[_selected[i]];
			_view = View.DiscoverDetail;
			return;
		}
		var rows = Rows();
		if (rows.Count == 0)
			return;
		var row = rows[_selected[i]];
		switch (row.Kind)
		{
			case RowKind.Plugin or RowKind.Mcp:
				_subject = row.Plugin;
				_view = View.InstalledDetail;
				break;
			case RowKind.BuiltInLink:
				SwitchTab((int)Tab.BuiltIn - (int)_tab);
				break;
			case RowKind.ToggleDisabled:
				_showDisabled = !_showDisabled;
				break;
			case RowKind.Skill:
				_subject = row.Skill;
				_view = View.BuiltInDetail;
				break;
			case RowKind.AddMarketplace:
				_source.Clear();
				_formError = null;
				_view = View.AddMarketplace;
				break;
			case RowKind.Marketplace:
				_subject = row.Marketplace;
				_view = View.MarketplaceDetail;
				break;
			case RowKind.Directory:
				SwitchTab((int)Tab.Discover - (int)_tab);
				_filter = 1;
				_selected[0] = 0;
				break;
			case RowKind.Error when row.Error!.Name == PluginDirectory.DisplayName:
				SwitchTab((int)Tab.Marketplaces - (int)_tab);
				_selected[(int)Tab.Marketplaces] = 1;
				break;
			case RowKind.Error when row.Error!.Kind == "marketplace":
				_subject = _marketplaces.FirstOrDefault(m => m.Name.Equals(row.Error.Name, StringComparison.OrdinalIgnoreCase));
				if (_subject is not null)
				{
					_tab = Tab.Marketplaces;
					_view = View.MarketplaceDetail;
				}
				break;
			case RowKind.Error:
				_subject = row.Error;
				_option = 1;
				_view = View.ConfirmUninstall;
				break;
		}
	}

	List<string> Options()
	{
		switch (_view)
		{
			case View.DiscoverDetail when _subject is DiscoverItem item:
				var options = new List<string>();
				if (item.Info.Installable)
					options.AddRange(["Install for you (user scope)", "Install for all collaborators on this repository (project scope)", "Install for you, in this repo only (local scope)"]);
				if (item.Info.Homepage is not null)
					options.Add("Open homepage");
				if (GitHubRepo(item) is not null)
					options.Add("View on GitHub");
				if (RepositoryUrl(item) is { } repository && repository != item.Info.Homepage)
					options.Add("View repository");
				options.Add("Not now");
				return options;
			case View.InstalledDetail when _subject is InstalledPluginInfo plugin:
				var list = new List<string>
				{
					plugin.Enabled ? "Disable plugin" : "Enable plugin",
					_manager.IsFavorite(plugin.Id) ? "Remove from favorites" : "Add to favorites",
					"Mark for update",
					"Update now",
					"Uninstall",
				};
				if (Details(plugin.Id)?.Homepage is not null)
					list.Add("Open homepage");
				list.Add("Back to plugin list");
				return list;
			case View.BuiltInDetail:
				return ["Back to plugin list"];
			case View.MarketplaceDetail when _subject is MarketplaceInfo marketplace:
				return [$"Browse plugins ({marketplace.Plugins.Count})", $"Update marketplace (last updated {LastUpdated(marketplace)})", "Remove marketplace"];
			case View.ConfirmUninstall:
				return ["Yes, uninstall", "No, cancel"];
		}
		return [];
	}

	void HandleDetail(Key key)
	{
		var options = Options();
		switch (key.Kind)
		{
			case KeyKind.Escape:
				_view = View.List;
				return;
			case KeyKind.Left or KeyKind.Right when _view is not (View.MarketplaceDetail or View.ConfirmUninstall):
				SwitchTab(key.Kind == KeyKind.Left ? -1 : 1);
				return;
			case KeyKind.Up:
				_option = Math.Max(0, _option - 1);
				return;
			case KeyKind.Down or KeyKind.Tab:
				_option = Math.Min(options.Count - 1, _option + 1);
				return;
			case KeyKind.Enter when options.Count > 0:
				Choose(options[_option]);
				return;
		}
	}

	void Choose(string option)
	{
		switch (_subject)
		{
			case DiscoverItem item:
				if (option.StartsWith("Install", StringComparison.Ordinal))
				{
					var scope = option.Contains("(project scope)", StringComparison.Ordinal) ? PluginScope.Project
						: option.Contains("(local scope)", StringComparison.Ordinal) ? PluginScope.Local : PluginScope.User;
					Busy($"Installing {item.Info.Name}…", async () => item.Listing is { } listing
						? (object?)await _manager.InstallAsync(listing, scope).ConfigureAwait(false)
						: (object?)await _manager.InstallAsync(item.Id, scope).ConfigureAwait(false), _ =>
					{
						_installed.Add(item.Id);
						Close();
					});
				}
				else if (option == "Open homepage")
					_openUrl(item.Info.Homepage!);
				else if (option == "View on GitHub")
					_openUrl("https://github.com/" + GitHubRepo(item));
				else if (option == "View repository")
					_openUrl(RepositoryUrl(item)!);
				else
					_view = View.List;
				return;
			case InstalledPluginInfo plugin:
				switch (option)
				{
					case "Disable plugin" or "Enable plugin":
						_view = View.List;
						SetEnabled(plugin, option == "Enable plugin");
						return;
					case "Add to favorites" or "Remove from favorites":
						_manager.SetFavorite(plugin.Id, option == "Add to favorites");
						Status(option == "Add to favorites" ? $"Added {NameOf(plugin.Id)} to favorites." : $"Removed {NameOf(plugin.Id)} from favorites.");
						return;
					case "Mark for update":
						if (!_marked.Contains(plugin.Id, StringComparer.OrdinalIgnoreCase))
							_marked.Add(plugin.Id);
						Status($"Marked {NameOf(plugin.Id)} for update. It updates when you close this menu.");
						return;
					case "Update now":
						Busy($"Updating {NameOf(plugin.Id)}…", async () => (object?)await _manager.UpdateAsync(plugin.Id, plugin.Scope).ConfigureAwait(false), result =>
						{
							_changed |= result is not null;
							Status(result is InstalledPluginInfo updated ? $"Updated {NameOf(plugin.Id)} to {updated.Version}. Applies when you close this menu." : $"{NameOf(plugin.Id)} is up to date.");
						});
						return;
					case "Uninstall":
						Run(() => _manager.Uninstall(plugin.Id, plugin.Scope), () =>
						{
							_changed = true;
							_view = View.List;
							Status($"Uninstalled {NameOf(plugin.Id)}. Applies when you close this menu.");
						});
						return;
					case "Open homepage":
						if (Details(plugin.Id)?.Homepage is { } homepage)
							_openUrl(homepage);
						return;
					default:
						_view = View.List;
						return;
				}
			case MarketplaceInfo marketplace:
				if (option.StartsWith("Browse", StringComparison.Ordinal))
				{
					_filter = FilterNames().IndexOf(marketplace.Name) + 1;
					_tab = Tab.Discover;
					_view = View.List;
					_selected[0] = 0;
				}
				else if (option.StartsWith("Update", StringComparison.Ordinal))
					Busy($"Updating marketplace {marketplace.Name}…", async () => (object?)await _manager.UpdateMarketplacesAsync(marketplace.Name).ConfigureAwait(false), _ =>
					{
						_subject = _marketplaces.FirstOrDefault(m => m.Name == marketplace.Name);
						Status($"Updated marketplace {marketplace.Name}.");
					});
				else
					Run(() => _manager.RemoveMarketplace(marketplace.Name), () =>
					{
						_changed = true;
						_view = View.List;
						Status($"Removed marketplace {marketplace.Name}.");
					});
				return;
			case PluginError error:
				if (option == "Yes, uninstall")
				{
					var scope = error.Scope?.ToLowerInvariant() switch { "project" => PluginScope.Project, "local" => PluginScope.Local, _ => PluginScope.User };
					Run(() => _manager.Uninstall(error.Name, scope), () =>
					{
						_changed = true;
						Status($"Uninstalled {NameOf(error.Name)}. Applies when you close this menu.");
					});
				}
				_view = View.List;
				return;
			default:
				_view = View.List;
				return;
		}
	}

	void InstallChecked()
	{
		var ids = _checked.ToList();
		var listings = _listings.ToDictionary(l => l.PluginId, StringComparer.OrdinalIgnoreCase);
		Busy($"Installing {Plural(ids.Count, "plugin", "plugins")}…", async () =>
		{
			var failed = new List<string>();
			foreach (var id in ids)
			{
				try
				{
					if (listings.TryGetValue(id, out var listing))
						await _manager.InstallAsync(listing).ConfigureAwait(false);
					else
						await _manager.InstallAsync(id).ConfigureAwait(false);
					_pending.Enqueue(() => _installed.Add(id));
				}
				catch (PluginException e)
				{
					failed.Add($"{NameOf(id)}: {e.Message}");
				}
			}
			return (object?)failed;
		}, result =>
		{
			var failed = (List<string>)result!;
			_checked.Clear();
			if (failed.Count == 0)
				Close();
			else
				Status(string.Join(" ", failed), error: true);
		});
	}

	void HandleForm(Key key)
	{
		switch (key.Kind)
		{
			case KeyKind.Escape:
				_view = View.List;
				return;
			case KeyKind.Enter:
				var source = _source.Text.Trim();
				if (source.Length == 0)
					return;
				_formError = null;
				Busy("Adding marketplace…", async () => (object?)await _manager.AddMarketplaceAsync(source).ConfigureAwait(false), result =>
				{
					var added = (MarketplaceInfo)result!;
					_view = View.List;
					_tab = Tab.Marketplaces;
					Status($"Added marketplace {added.Name} ({Plural(added.Plugins.Count, "plugin", "plugins")}).");
				}, error => _formError = error);
				return;
			case KeyKind.Backspace:
				_source.Backspace();
				return;
			case KeyKind.Left:
				_source.Left();
				return;
			case KeyKind.Right:
				_source.Right();
				return;
			case KeyKind.Char or KeyKind.Paste:
				_source.Insert(key.Text.ReplaceLineEndings(""));
				return;
		}
	}

	// ---------------------------------------------------------------- work

	void Status(string text, bool error = false)
	{
		_status = text;
		_statusError = error;
	}

	/// <summary>Runs quick file work at once; an error shows as the status line.</summary>
	void Run(Action work, Action done)
	{
		try
		{
			work();
			Reload();
			done();
		}
		catch (Exception e) when (e is PluginException or InvalidOperationException or IOException or UnauthorizedAccessException)
		{
			Status(e.Message, error: true);
		}
	}

	/// <summary>Runs long work (git, downloads) off the interface thread; the screen shows <paramref name="what"/> and takes no keys meanwhile.</summary>
	void Busy(string what, Func<Task<object?>> work, Action<object?> done, Action<string>? failed = null)
	{
		_busy = what;
		_status = null;
		_ = Task.Run(async () =>
		{
			try
			{
				var result = await work().ConfigureAwait(false);
				_pending.Enqueue(() =>
				{
					_busy = null;
					Reload();
					done(result);
				});
			}
			catch (Exception e) when (e is PluginException or InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException)
			{
				_pending.Enqueue(() =>
				{
					_busy = null;
					Reload();
					if (failed is not null)
						failed(e.Message);
					else
						Status(e.Message, error: true);
				});
			}
			_redraw();
		});
	}

	/// <summary>Applies what finished off the interface thread; called on the interface thread before drawing or handling a key.</summary>
	void Drain()
	{
		while (_pending.TryDequeue(out var action))
			action();
	}

	// ---------------------------------------------------------------- drawing

	public override List<string> Render(int width)
	{
		Drain();
		Clamp();
		var w = Math.Max(30, width);
		var lines = new List<string> { new string('▔', w) };
		if (_view == View.AddMarketplace)
		{
			lines.AddRange(Form(w));
			return lines;
		}
		lines.Add("  " + TabLine());
		lines.Add("");
		var body = _view switch
		{
			View.DiscoverDetail => DiscoverDetail(w),
			View.InstalledDetail => InstalledDetail(w),
			View.BuiltInDetail => BuiltInDetail(w),
			View.MarketplaceDetail => MarketplaceDetail(w),
			View.ConfirmUninstall => ConfirmUninstall(w),
			_ when _tab == Tab.Stats => StatsBody(w),
			_ => ListBody(w),
		};
		lines.AddRange(body);
		if (_busy is not null)
		{
			lines.Add("");
			lines.Add("  " + Ansi.Fg(Accent, "✻") + " " + _busy);
		}
		lines.Add("");
		lines.Add("  " + Ansi.Fg(Gray, TextWidth.Truncate(Footer(), w - 3)));
		return lines;
	}

	string TabLine()
	{
		var parts = new List<string> { Ansi.Bold("Plugins") };
		var errors = AllErrors().Count;
		for (var i = 0; i < TabNames.Length; i++)
		{
			var name = TabNames[i] + (i == (int)Tab.Errors && errors > 0 ? $" ({errors})" : "");
			// As Claude Code draws it: while the tab row has the focus (a tab with nothing to select), the tab is in the suggestion color;
			// while its list has it, the tab is inverted.
			parts.Add(i != (int)_tab ? " " + name + " "
				: HeaderFocused ? Ansi.Bold(Ansi.Bg(Accent, Ansi.Fg(Theme.InverseText, " " + name + " ")))
				: Ansi.Inverse(Ansi.Bold(" " + name + " ")));
		}
		return string.Join(" ", parts);
	}

	/// <summary>True when nothing below the tabs takes the keys: the Stats tab, or a list with nothing in it and no search box.</summary>
	bool HeaderFocused => _view == View.List && (_tab == Tab.Stats || (!HasSearch && Count() == 0));

	List<string> ListBody(int w)
	{
		var lines = new List<string>();
		var i = (int)_tab;
		if (HasSearch)
		{
			var placeholder = _tab switch { Tab.Installed => "Search installed items…", Tab.BuiltIn => "Search built-in plugins…", _ => "Search plugins…" };
			var text = _search[i].Length > 0 ? ConsoleText.Sanitize(_search[i]) + (_typing ? Ansi.Inverse(" ") : "") : (_typing ? Ansi.Inverse(" ") : "") + Ansi.Fg(Gray, placeholder);
			lines.Add("  " + Ansi.Fg(Gray, "⌕") + " " + text);
			lines.Add("");
		}
		if (_status is { } status)
		{
			lines.Add("  " + (_statusError ? Ansi.Fg(Red, "✘ " + TextWidth.Truncate(ConsoleText.Sanitize(status), w - 6)) : Ansi.Fg(Green, "✔") + " " + TextWidth.Truncate(ConsoleText.Sanitize(status), w - 6)));
			lines.Add("");
		}
		switch (_tab)
		{
			case Tab.Discover:
				lines.AddRange(DiscoverList(w));
				break;
			case Tab.Errors:
				lines.AddRange(ErrorList(w));
				break;
			default:
				lines.AddRange(RowList(w));
				break;
		}
		return lines;
	}

	/// <summary>How many lines the list may take: the terminal's height less what is around it.</summary>
	int Budget(int used) => Math.Max(4, _height() - used - 8);

	/// <summary>Picks the rows to show around the selection so that they fit <paramref name="budget"/> lines; returns their range and the counts hidden above and below.</summary>
	static (int From, int To) Window(IReadOnlyList<int> heights, int selected, int budget)
	{
		if (heights.Sum() <= budget)
			return (0, heights.Count);
		var from = selected;
		var to = selected + 1;
		var used = heights[selected];
		// Grow downwards first, keeping a little room above, then upwards.
		while (true)
		{
			var grew = false;
			if (to < heights.Count && used + heights[to] <= budget - 2)
			{
				used += heights[to++];
				grew = true;
			}
			if (from > 0 && used + heights[from - 1] <= budget - 2)
			{
				used += heights[--from];
				grew = true;
			}
			if (!grew)
				break;
		}
		return (from, to);
	}

	List<string> DiscoverList(int w)
	{
		var lines = new List<string>();
		var available = Available();
		var filter = new List<string> { Choice(0, $"All {available.Count}") };
		var names = FilterNames();
		for (var m = 0; m < names.Count; m++)
			filter.Add(Choice(m + 1, $"{MarketplaceLabel(names[m])} {available.Count(a => InMarketplace(a, names[m]))}"));
		lines.Add("   " + string.Join(Ansi.Fg(Gray, " · "), filter) + "  " + Ansi.Fg(Gray, "(ctrl+s to filter by marketplace)"));
		lines.Add("");
		if (_directoryError is { } directoryError)
		{
			lines.AddRange(Wrapped($"⚠ Couldn't load marketplace '{PluginDirectory.MarketplaceName}': {PluginDirectory.DisplayName} is unavailable: {directoryError}. Showing available plugins.", w, Yellow));
			lines.Add("");
		}
		foreach (var broken in _marketplaces.Where(m => m.Error is not null))
		{
			lines.AddRange(Wrapped($"⚠ Couldn't load marketplace '{broken.Name}': {broken.Error}. Showing available plugins.", w, Yellow));
			lines.Add("");
		}
		var items = DiscoverItems();
		if (items.Count == 0)
		{
			if (_listingsLoading)
			{
				lines.Add("  " + Ansi.Fg(Accent, "✻") + " Loading plugins…");
				return lines;
			}
			lines.Add("  " + Ansi.Fg(Gray, _search[0].Length > 0 ? $"No plugins match \"{ConsoleText.Sanitize(_search[0])}\"" : _marketplaces.Count == 0 ? "No marketplaces yet. Add one in the Marketplaces tab." : "Every plugin of these marketplaces is installed."));
			return lines;
		}
		var nameWidth = Math.Min(Math.Max(10, items.Max(x => TextWidth.Of(x.Info.Name))), w / 2);
		var selected = Math.Min(_selected[0], items.Count - 1);
		var (from, to) = Window([.. items.Select(_ => 2)], selected, Budget(lines.Count + 4) - 1);
		if (from > 0)
			lines.Add("    " + Ansi.Fg(Gray, $"↑ {from} more"));
		for (var k = from; k < to; k++)
		{
			var item = items[k];
			var on = k == selected && !_typing;
			var box = _checked.Contains(item.Id, StringComparer.OrdinalIgnoreCase) ? "[✔]" : "[ ]";
			var name = TextWidth.Pad(TextWidth.Truncate(item.Info.Name, nameWidth), nameWidth);
			var right = MarketplaceLabel(item.Marketplace) + (item.Info.Installable ? "" : " · not supported");
			lines.Add("  " + (on ? Ansi.Fg(Accent, "❯") : " ") + " " + box + " " + (on ? Ansi.Fg(Accent, name) : name) + "   " + Ansi.Fg(Gray, right));
			if (item.Info.Description is { Length: > 0 } description)
				lines.Add("        " + Ansi.Fg(Gray, TextWidth.Truncate(ConsoleText.Sanitize(description.ReplaceLineEndings(" ")), w - 10)));
		}
		if (to < items.Count)
		{
			lines.Add("");
			lines.Add("    " + Ansi.Fg(Gray, $"↓ {items.Count - to} more"));
		}

		return lines;
	}

	string Choice(int index, string text) => index == _filter ? Ansi.Bold(Ansi.Fg(Accent, text)) : Ansi.Fg(Gray, text);

	List<string> RowList(int w)
	{
		var lines = new List<string>();
		var rows = Rows();
		if (rows.Count == 0)
		{
			var what = _tab switch { Tab.Installed => "installed items", Tab.BuiltIn => "built-in plugins", _ => "items" };
			lines.Add("  " + Ansi.Fg(Gray, _search[(int)_tab].Length > 0 ? $"No {what} match \"{ConsoleText.Sanitize(_search[(int)_tab])}\"" : _tab == Tab.Installed ? "No plugins installed. Find one in the Discover tab." : "Nothing here."));
			return lines;
		}
		var selected = _selected[(int)_tab];
		var nameWidth = Math.Max(8, rows.Where(r => r.Kind is RowKind.Plugin or RowKind.Mcp or RowKind.Skill).Select(r => TextWidth.Of(r.Text) + (r.Kind == RowKind.Mcp && r.On ? 2 : 0)).DefaultIfEmpty(0).Max());
		var marketplaceWidth = rows.Where(r => r.Kind is RowKind.Marketplace or RowKind.Directory).Select(r => TextWidth.Of(r.Text)).DefaultIfEmpty(0).Max();
		var drawn = rows.Select((row, k) => DrawRow(row, k == selected && !_typing, nameWidth, marketplaceWidth, w)).ToList();
		var (from, to) = Window([.. drawn.Select(d => d.Count)], selected, Budget(lines.Count + 4));
		if (from > 0)
			lines.Add("    " + Ansi.Fg(Gray, $"↑ {rows.Take(from).Count(r => r.Selectable)} more"));
		for (var k = from; k < to; k++)
			lines.AddRange(k == from && drawn[k].Count > 1 && drawn[k][0].Length == 0 ? drawn[k].Skip(1) : drawn[k]);
		if (to < rows.Count)
			lines.Add("    " + Ansi.Fg(Gray, $"↓ {rows.Skip(to).Count(r => r.Selectable)} more"));
		return lines;
	}

	List<string> DrawRow(Row row, bool on, int nameWidth, int marketplaceWidth, int w)
	{
		var pointer = on ? Ansi.Fg(Accent, "❯") : " ";
		string Label(string text) => on ? Ansi.Fg(Accent, text) : text;
		switch (row.Kind)
		{
			case RowKind.Header:
				return ["", "    " + Ansi.Bold(row.Text)];
			case RowKind.Plugin:
			{
				var plugin = row.Plugin!;
				var errors = ErrorCount(plugin.Id);
				var icon = !row.On ? "◯" : errors > 0 ? "✘" : "✔";
				var iconColored = on ? Ansi.Fg(Accent, icon) : !row.On ? Ansi.Fg(Gray, icon) : errors > 0 ? Ansi.Fg(Red, icon) : Ansi.Fg(Green, icon);
				var info = !row.On ? Ansi.Fg(Gray, "off · " + MarketplaceOf(plugin.Id))
					: errors > 0 ? $"{Plural(errors, "error", "errors")} · {MarketplaceOf(plugin.Id)}" : Ansi.Fg(Gray, MarketplaceOf(plugin.Id));
				return ["  " + pointer + " " + iconColored + " " + Label(TextWidth.Pad(row.Text, nameWidth)) + "    " + Ansi.Fg(Gray, "Plugin") + "  " + info];
			}
			case RowKind.Mcp:
			{
				var icon = row.On ? "✔" : "◯";
				var iconColored = on ? Ansi.Fg(Accent, icon) : row.On ? Ansi.Fg(Green, icon) : Ansi.Fg(Gray, icon);
				var inPlace = row.On || _toggled.Contains(row.Plugin!.Id + "|mcp|" + row.Server);
				var name = inPlace ? "└ " + row.Text : row.Text;
				var info = row.On ? "" : Ansi.Fg(Gray, "off · from " + NameOf(row.Plugin!.Id));
				return [("  " + pointer + " " + iconColored + " " + Label(TextWidth.Pad(name, nameWidth)) + "    " + Ansi.Fg(Gray, "MCP   ") + "  " + info).TrimEnd()];
			}
			case RowKind.BuiltInLink or RowKind.ToggleDisabled:
				return ["", "  " + pointer + " " + Label(row.Text)];
			case RowKind.Skill:
			{
				var skill = row.Skill!;
				var icon = on ? Ansi.Fg(Accent, "✔") : Ansi.Fg(Green, "✔");
				var description = TextWidth.Truncate(ConsoleText.Sanitize(skill.Description.ReplaceLineEndings(" ")), Math.Max(10, w - nameWidth - 12));
				return ["  " + pointer + " " + icon + " " + Label(TextWidth.Pad(row.Text, nameWidth)) + "  " + Ansi.Fg(Gray, description)];
			}
			case RowKind.AddMarketplace:
				return ["  " + pointer + " + " + Label("Add marketplace")];
			case RowKind.Directory:
			{
				var name = TextWidth.Pad(row.Text, Math.Max(marketplaceWidth, TextWidth.Of(row.Text)));
				if (_directoryError is not null || (!_listingsStarted && !_listingsLoading))
					return ["  " + pointer + " " + (on ? Ansi.Fg(Accent, "⚠") : Ansi.Fg(Yellow, "⚠")) + " " + Label(name) + "   " + Ansi.Fg(Gray, "not loaded"), "      " + Ansi.Fg(Gray, "Built in")];
				var installed = _installedPlugins.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count(id => PluginDirectory.IsDirectory(MarketplaceOf(id)));
				var info = _listingsLoading ? "loading…" : $"{_listings.Count} available · {installed} installed";
				return ["  " + pointer + " " + (on ? Ansi.Fg(Accent, "✔") : Ansi.Fg(Green, "✔")) + " " + Label(name) + "   " + Ansi.Fg(Gray, info), "      " + Ansi.Fg(Gray, "Built in")];
			}
			case RowKind.Marketplace:
			{
				var m = row.Marketplace!;
				var name = TextWidth.Pad(m.Name, marketplaceWidth);
				if (m.Error is not null)
					return ["  " + pointer + " " + (on ? Ansi.Fg(Accent, "⚠") : Ansi.Fg(Yellow, "⚠")) + " " + Label(name) + "   " + Ansi.Fg(Gray, "not loaded"), "      " + Ansi.Fg(Gray, TextWidth.Truncate(m.Source, w - 8))];
				var installed = _installedPlugins.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count(id => MarketplaceOf(id).Equals(m.Name, StringComparison.OrdinalIgnoreCase));
				var info = $"{m.Plugins.Count} available · {installed} installed · updated {Ago(m.LastUpdated)}";
				return ["  " + pointer + " " + (on ? Ansi.Fg(Accent, "✔") : Ansi.Fg(Green, "✔")) + " " + Label(name) + "   " + Ansi.Fg(Gray, info), "      " + Ansi.Fg(Gray, TextWidth.Truncate(m.Source, w - 8))];
			}
		}
		return [];
	}

	List<string> ErrorList(int w)
	{
		var lines = new List<string>();
		var errors = AllErrors();
		if (errors.Count == 0)
		{
			lines.Add("  " + Ansi.Fg(Gray, "No plugin or marketplace errors."));
			return lines;
		}
		var selected = Math.Min(_selected[4], errors.Count - 1);
		var (from, to) = Window([.. errors.Select(_ => 2)], selected, Budget(lines.Count + 10));
		for (var k = from; k < to; k++)
		{
			var e = errors[k];
			var on = k == selected;
			var title = e.Kind == "plugin" ? $"{NameOf(e.Name)} @ {MarketplaceOf(e.Name)}" : e.Name;
			lines.Add(on ? "  " + Ansi.Fg(Accent, "❯ ✘ " + title) + (e.Scope is { } s ? "   " + Ansi.Fg(Gray, s) : "")
				: "    " + Ansi.Fg(Red, "✘") + " " + title + (e.Scope is { } scope ? "   " + Ansi.Fg(Gray, scope) : ""));
			lines.Add("      " + Ansi.Fg(Gray, TextWidth.Truncate(ConsoleText.Sanitize(e.Message), w - 8)));
		}
		var current = errors[selected];
		lines.Add("");
		lines.AddRange(Wrapped("✘ " + current.Message, w, Red));
		if (current.Hint is { } hint)
		{
			lines.Add("");
			lines.AddRange(Wrapped(hint, w, null));
		}
		return lines;
	}

	// ---------------------------------------------------------------- detail pages

	List<string> OptionLines(List<string> options)
	{
		var lines = new List<string>();
		for (var k = 0; k < options.Count; k++)
			lines.Add(k == _option ? "  " + Ansi.Fg(Accent, "❯ " + options[k]) : "    " + options[k]);
		return lines;
	}

	static string Field(string label, string value, int width = 14) => "  " + Ansi.Bold(label) + new string(' ', Math.Max(1, width - label.Length)) + ConsoleText.Sanitize(value);

	List<string> Components(PluginDetails details)
	{
		var lines = new List<string>();
		void Add(string label, IReadOnlyList<string> items)
		{
			if (items.Count > 0)
				lines.Add("  ● " + Ansi.Fg(Gray, $"{label}: {string.Join(", ", items)}"));
		}
		Add("Skills", details.SkillNames);
		Add("Commands", details.CommandNames);
		Add("Agents", details.AgentNames);
		Add("Hooks", details.HookEvents);
		Add("MCP servers", details.McpServerNames);
		Add("LSP servers", details.LspServers);
		return lines;
	}

	/// <summary>A plugin's page in Discover, as Claude Code draws it.</summary>
	List<string> DiscoverDetail(int w)
	{
		var item = (DiscoverItem)_subject!;
		var preview = item.Info.Installable && item.Listing is null ? Preview(item.Id) : null;
		var lines = new List<string> { "  " + Ansi.Bold(item.Info.Name), "", Field("Marketplace:", MarketplaceLabel(item.Marketplace)) };
		if (item.AlsoListedIn is { Count: > 0 } also)
			lines.Add(new string(' ', 16) + ConsoleText.Sanitize("Also listed in " + string.Join(", ", also)));
		if (item.Info.Version is { } version)
			lines.Add(Field("Version:", version));
		if ((item.Info.Author ?? preview?.Author) is { } author)
			lines.Add(Field("Author:", author));
		if (item.Listing is { } listing)
		{
			if (RepositoryText(item) is { } repository)
				lines.Add("  " + Ansi.Fg(Gray, ConsoleText.Sanitize("Repository: " + repository)));
			if (listing.Commit is { Length: > 0 } commit)
				lines.Add("  " + Ansi.Fg(Gray, $"Installs exactly commit {commit[..Math.Min(7, commit.Length)]}, the commit the {PluginDirectory.DisplayName} lists"));
		}
		if (item.Info.Description is { Length: > 0 } description)
		{
			lines.Add("");
			lines.AddRange(Paragraph(description, w));
		}
		lines.Add("");
		if (!item.Info.Installable)
		{
			lines.AddRange(Wrapped($"✘ This plugin's source type \"{item.Info.SourceKind}\" is not supported by BeanCode yet.", w, Red));
		}
		else
		{
			lines.Add("  " + Ansi.Bold("Will install:"));
			var components = preview is null ? [] : Components(preview);
			if (components.Count > 0)
				lines.AddRange(components);
			else
				lines.Add("  " + Ansi.Fg(Gray, item.Info.SourceKind == "path" ? "Components will be discovered at installation" : "Component summary not available for remote plugin"));
			lines.Add("");
			lines.AddRange(Warning(w));
		}
		if (_status is { } status)
		{
			lines.Add("");
			lines.AddRange(Wrapped((_statusError ? "✘ " : "✔ ") + status, w, _statusError ? Red : Green));
		}
		lines.Add("");
		lines.AddRange(OptionLines(Options()));
		return lines;
	}

	/// <summary>Claude Code's warning before an install: "⚠" in the brand color, the words gray and in italics.</summary>
	static List<string> Warning(int w)
	{
		var wrapped = TextWidth.Wrap(RiskWarning, Math.Max(10, w - 6));
		return [.. wrapped.Select((l, k) => (k == 0 ? "  " + Ansi.Fg(Theme.Brand, "⚠") + " " : "    ") + Ansi.Italic(Ansi.Fg(Gray, l)))];
	}

	// ---------------------------------------------------------------- Stats

	/// <summary>
	/// The Stats tab, Claude Code's skill usage report: every skill this session loaded (not the built-in ones) with its line in the model's list,
	/// its tokens of the last 7 days, its uses and its last use; what to do about the unused ones; and the plugins not used recently.
	/// </summary>
	List<string> StatsBody(int w)
	{
		var report = _stats?.Invoke() ?? new SkillStatsReport([], []);
		var lines = new List<string> { "  " + Ansi.Bold("Skills loaded this session"), "" };
		var rows = report.Skills;
		if (rows.Count == 0)
		{
			lines.Add("  " + Ansi.Fg(Gray, "No skills loaded yet"));
			lines.Add("  " + Ansi.Fg(Gray, "Add one in .beancode/skills, or install a plugin."));
		}
		else
		{
			var narrow = w < 72;
			var showLast = !narrow || w >= 48;
			var context = rows.Select(r => r.ListingTokens is { } t ? ContextText(t) : "-").ToList();
			var week = rows.Select(r => r.WeekTokens is { } t ? Compact(t) : "-").ToList();
			var last = rows.Select(r => r.DaysSinceUse switch { null => "never", 0 => "today", var d => $"{d} {(d == 1 ? "day" : "days")}" }).ToList();
			var sourceMax = w < 100 ? 14 : 24;
			var sourceWidth = Math.Min(sourceMax, Math.Max(6, rows.Max(r => TextWidth.Of(r.Source))));
			var contextWidth = Math.Max(7, context.Max(TextWidth.Of));
			var weekWidth = Math.Max(9, week.Max(TextWidth.Of));
			var usesWidth = Math.Max(4, rows.Max(r => r.Uses.ToString(CultureInfo.InvariantCulture).Length));
			var fixedWidth = (narrow ? 0 : sourceWidth + 2 + weekWidth + 2) + contextWidth + 2 + usesWidth + (showLast ? 2 + 9 : 0);
			var nameWidth = Math.Max(Math.Min(12, rows.Max(r => TextWidth.Of(r.Name))), Math.Min(rows.Max(r => TextWidth.Of(r.Name)), w - 4 - fixedWidth - 2));
			string Line(string name, string source, string ctx, string wk, string uses, string used, bool header)
			{
				string Cell(string text) => header ? Ansi.Bold(text) : text;
				var line = "  " + Cell(TextWidth.Pad(TextWidth.Truncate(name, nameWidth), nameWidth));
				if (!narrow)
					line += "  " + (header ? Ansi.Bold(TextWidth.Pad(source, sourceWidth)) : Ansi.Fg(Gray, TextWidth.Pad(TextWidth.Truncate(source, sourceWidth), sourceWidth)));
				line += "  " + Cell(ctx.PadLeft(contextWidth));
				if (!narrow)
					line += "  " + Cell(wk.PadLeft(weekWidth));
				line += "  " + Cell(uses.PadLeft(usesWidth));
				if (showLast)
					line += "  " + Cell(used);
				return line.TrimEnd();
			}
			var table = new List<string> { Line("Skill", "Source", "Context", "7d tokens", "Uses", "Last used", true) };
			for (var i = 0; i < rows.Count; i++)
				table.Add(Line(rows[i].Name, rows[i].Source, context[i], week[i], rows[i].Uses.ToString(CultureInfo.InvariantCulture), last[i], false));
			lines.AddRange(table);
			lines.Add("");
			lines.AddRange(Wrapped("context = this skill's one-line listing in the system prompt, included every turn", w, Gray));
			lines.AddRange(Wrapped("(dash = not in the current listing, costs nothing; full SKILL.md loads only when it runs)", w, Gray));
			if (!narrow)
				lines.AddRange(Wrapped("7d tokens = tokens attributed to the skill over the last 7 days of sessions on this machine", w, Gray));
			lines.Add("");
			var unused = rows.Where(r => r.Uses == 0 && r.ListingTokens is not null).ToList();
			var owned = unused.Where(r => r.Plugin is null).ToList();
			var usedPlugins = new HashSet<string>(rows.Where(r => r.Uses > 0 && r.Plugin is not null).Select(r => r.Plugin!), StringComparer.OrdinalIgnoreCase);
			var fromPlugins = unused.Where(r => r.Plugin is not null && !usedPlugins.Contains(r.Plugin)).ToList();
			if (owned.Count > 0)
				lines.AddRange(Info($"{Plural(owned.Count, "skill", "skills")} loaded but never used. Each one adds to the system prompt every turn. Delete in /skills, or remove from .beancode/skills.", w));
			if (fromPlugins.Count > 0)
			{
				var plugins = fromPlugins.Select(r => r.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				lines.AddRange(Info($"{fromPlugins.Count} plugin {(fromPlugins.Count == 1 ? "skill" : "skills")} loaded but never used, from {string.Join(", ", plugins)}. Each one adds to the system prompt every turn. "
					+ $"Plugin skills can't be turned off individually. Turn off {(plugins.Count == 1 ? "the plugin" : "those plugins")} in the Installed tab.", w));
			}
			if (rows.All(r => r.Uses > 0))
				lines.Add("  " + Ansi.Fg(Green, "✔ All loaded skills have been used at least once."));
		}
		if (report.UnusedPlugins.Count > 0)
		{
			lines.Add("");
			lines.Add("  " + Ansi.Bold("Plugins not used recently"));
			var width = report.UnusedPlugins.Max(p => TextWidth.Of(p.Name));
			foreach (var plugin in report.UnusedPlugins)
				lines.Add("  " + TextWidth.Pad(plugin.Name, width) + "  " + Ansi.Fg(Gray, $"last used {plugin.DaysSinceLastUse}d ago"));
			lines.Add("");
			lines.Add("  " + Ansi.Fg(Gray, "Manage these in the Installed tab"));
		}
		// What does not fit scrolls (↑/↓), with Claude Code's arrows at the right edge.
		var budget = Math.Max(4, _height() - 8);
		if (lines.Count <= budget)
		{
			_statsScroll = 0;
			return lines;
		}
		_statsScroll = Math.Min(_statsScroll, lines.Count - budget);
		var shown = lines.Skip(_statsScroll).Take(budget).ToList();
		if (_statsScroll > 0)
			shown[0] = TextWidth.Pad(shown[0], w - 1) + "↑";
		if (_statsScroll + budget < lines.Count)
			shown[^1] = TextWidth.Pad(shown[^1], w - 1) + "↓";
		return shown;
	}

	bool StatsScrolls => _tab == Tab.Stats && _view == View.List && _stats is not null && StatsBody(200).Any(l => l.EndsWith('↓') || l.EndsWith('↑'));

	/// <summary>Claude Code's "ℹ" note: the sign and the words in the suggestion color.</summary>
	static List<string> Info(string text, int w) =>
		[.. TextWidth.Wrap(text, Math.Max(10, w - 6)).Select((l, k) => (k == 0 ? "  " + Ansi.Fg(Accent, "ℹ") + " " : "    ") + Ansi.Fg(Accent, l))];

	/// <summary>"&lt; 20", or "~" and the count rounded to tens ("~340", "~1.2k"), as Claude Code shows a listing's tokens.</summary>
	static string ContextText(int tokens) => tokens < 20 ? "< 20" : "~" + Compact((long)Math.Round(tokens / 10d) * 10);

	/// <summary>A count as Claude Code shortens it: 340, 1.2k, 3m.</summary>
	static string Compact(long n)
	{
		if (n < 1000)
			return n.ToString(CultureInfo.InvariantCulture);
		long unit = 1000;
		foreach (var suffix in "kmbt")
		{
			var tenths = (n * 10 + unit / 2) / unit;
			if (tenths < 10_000)
				return (tenths / 10).ToString(CultureInfo.InvariantCulture) + (tenths % 10 == 0 ? "" : "." + (tenths % 10).ToString(CultureInfo.InvariantCulture)) + suffix;
			unit *= 1000;
		}
		return n.ToString(CultureInfo.InvariantCulture);
	}

	List<string> InstalledDetail(int w)
	{
		var plugin = (InstalledPluginInfo)_subject!;
		var details = Details(plugin.Id);
		var lines = new List<string> { "  " + Ansi.Bold(NameOf(plugin.Id)), "" };
		var errors = _errors.Where(e => e.Kind == "plugin" && e.Name.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase)).ToList();
		if (errors.Count > 0)
		{
			lines.Add("  " + Ansi.Bold(Plural(errors.Count, "error", "errors") + ":"));
			foreach (var error in errors)
			{
				lines.AddRange(Wrapped("✘ " + error.Message, w, Red));
				if (error.Hint is { } hint)
					lines.Add("    " + Ansi.Fg(Gray, TextWidth.Truncate(hint, w - 6)));
			}
			lines.Add("");
		}
		var used = _manager.LastUsed(plugin.Id) is { } last ? " · " + LastUsedText(last) : "";
		lines.Add(Field("Status:", (plugin.Enabled ? "on" : "off") + used));
		lines.Add(Field("Marketplace:", MarketplaceOf(plugin.Id)));
		lines.Add(Field("Scope:", plugin.Scope.ToString().ToLowerInvariant()));
		if (plugin.Version is { } version)
			lines.Add(Field("Version:", version));
		if (details?.Author is { } author)
			lines.Add(Field("Author:", author));
		if (details?.Description is { Length: > 0 } description)
		{
			lines.Add("");
			lines.AddRange(Paragraph(description, w));
		}
		if (details is not null && Components(details) is { Count: > 0 } components)
		{
			lines.Add("");
			lines.Add("  " + Ansi.Bold("Installed components:"));
			lines.AddRange(components);
		}
		if (_status is { } status)
		{
			lines.Add("");
			lines.AddRange(Wrapped((_statusError ? "✘ " : "✔ ") + status, w, _statusError ? Red : Green));
		}
		lines.Add("");
		lines.AddRange(OptionLines(Options()));
		return lines;
	}

	List<string> BuiltInDetail(int w)
	{
		var skill = (Skill)_subject!;
		var lines = new List<string>
		{
			"  " + Ansi.Bold(skill.Name), "",
			Field("Status:", "on"), Field("Default:", "on"), Field("ID:", skill.Name + "@builtin"), Field("Marketplace:", "builtin"), Field("Scope:", "builtin"), "",
		};
		lines.AddRange(Paragraph(skill.Description, w));
		lines.Add("");
		lines.AddRange(OptionLines(Options()));
		return lines;
	}

	List<string> MarketplaceDetail(int w)
	{
		var marketplace = (MarketplaceInfo)_subject!;
		var lines = new List<string> { "  " + Ansi.Bold(marketplace.Name), "", Field("Source:", marketplace.Source, 12), Field("Available:", Plural(marketplace.Plugins.Count, "plugin", "plugins"), 12) };
		var installed = _installedPlugins.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Where(id => MarketplaceOf(id).Equals(marketplace.Name, StringComparison.OrdinalIgnoreCase)).Select(NameOf).ToList();
		if (installed.Count > 0)
			lines.Add(Field("Installed:", string.Join(", ", installed), 12));
		if (marketplace.Error is { } error)
		{
			lines.Add("");
			lines.AddRange(Wrapped($"✘ Couldn't load marketplace '{marketplace.Name}': {error}", w, Red));
		}
		if (_status is { } status)
		{
			lines.Add("");
			lines.AddRange(Wrapped((_statusError ? "✘ " : "✔ ") + status, w, _statusError ? Red : Green));
		}
		lines.Add("");
		lines.AddRange(OptionLines(Options()));
		return lines;
	}

	List<string> ConfirmUninstall(int w)
	{
		var error = (PluginError)_subject!;
		var lines = new List<string> { "  " + Ansi.Bold($"Uninstall {NameOf(error.Name)} @ {MarketplaceOf(error.Name)}?"), "", "  Uninstalling this plugin clears its error.", "" };
		lines.AddRange(OptionLines(Options()));
		return lines;
	}

	List<string> Form(int w)
	{
		var lines = new List<string> { "  " + Ansi.Bold("Add marketplace"), "", "  Marketplace source" };
		lines.Add(_source.Text.Length == 0
			? "  " + Ansi.Fg(Gray, "> ") + Ansi.Inverse(Ansi.Fg(Gray, "a")) + Ansi.Dim(Ansi.Fg(Gray, "nthropics/claude-plugins-official"))
			: "  " + Ansi.Fg(Gray, "> ") + ConsoleText.Sanitize(_source.Text) + Ansi.Inverse(" "));
		if (_formError is { } error)
			lines.AddRange(Wrapped("✘ " + error, w, Red));
		if (_busy is { } busy)
			lines.Add("  " + Ansi.Fg(Accent, "✻") + " " + busy);
		lines.Add("");
		foreach (var (label, example) in new[] { ("GitHub:", "owner/repo"), ("SSH:", "git@github.com:owner/repo.git"), ("URL:", "https://example.com/marketplace.json"), ("Folder:", "./path/to/marketplace") })
			lines.Add("  " + Ansi.Fg(Gray, label + new string(' ', 9 - label.Length) + example));
		lines.Add("");
		lines.Add("  " + Ansi.Fg(Gray, "Enter to add · Esc to cancel"));
		return lines;
	}

	// ---------------------------------------------------------------- footer and small helpers

	string Footer()
	{
		switch (_view)
		{
			case View.DiscoverDetail or View.InstalledDetail or View.BuiltInDetail:
				return "↑/↓ to navigate · ←/→ to switch · Enter to select · Esc to go back";
			case View.MarketplaceDetail:
				return "↑/↓ to navigate · Enter to select · Esc to go back";
			case View.ConfirmUninstall:
				return "Enter to confirm · Esc to cancel";
		}
		if (_tab == Tab.Stats)
			return (StatsScrolls ? "↑/↓ to scroll · " : "") + "←/→ to switch · Esc to close";
		var count = Count();
		if (_typing)
			return count > 0 ? "↓ to navigate · Esc to clear" : "Esc to clear";
		var parts = new List<string>();
		var selected = _selected[(int)_tab];
		// As in Claude Code: "↑/↓" whenever there is more than one item; one item under a search box can go up to it.
		var items = _tab == Tab.Discover ? count : Rows().Count(r => r.Selectable);
		if (items > 1)
			parts.Add("↑/↓ to navigate");
		else if (items == 1 && HasSearch)
			parts.Add("↑ to navigate");
		parts.Add("←/→ to switch");
		var row = _tab is Tab.Installed or Tab.BuiltIn && count > 0 ? Rows()[selected] : null;
		if (_tab == Tab.Discover && count > 0 || row?.Kind is RowKind.Plugin or RowKind.Mcp or RowKind.Skill)
			parts.Add("Space to toggle");
		if (_tab == Tab.Discover && _checked.Count > 0)
			parts.Add($"i to install {_checked.Count}");
		if (row?.Kind is RowKind.Plugin or RowKind.Mcp)
			parts.Add("f to favorite");
		if (HasSearch)
			parts.Add("/ to search");
		if (count > 0)
			parts.Add(_tab == Tab.Errors ? "Enter to resolve" : "Enter to select");
		parts.Add("Esc to close");
		return string.Join(" · ", parts);
	}

	/// <summary>Text wrapped to the screen with the margin of the screen, continuation lines indented two more, in <paramref name="color"/>.</summary>
	static List<string> Wrapped(string text, int w, Rgb? color)
	{
		var wrapped = TextWidth.Wrap(ConsoleText.Sanitize(text.ReplaceLineEndings(" ")), Math.Max(10, w - 6));
		return [.. wrapped.Select((l, k) => (k == 0 ? "  " : "    ") + (color is { } c ? Ansi.Fg(c, l) : l))];
	}

	/// <summary>A paragraph (a description): every line at the screen's margin, as Claude Code draws it.</summary>
	static List<string> Paragraph(string text, int w) =>
		[.. TextWidth.Wrap(ConsoleText.Sanitize(text.ReplaceLineEndings(" ")), Math.Max(10, w - 4)).Select(l => "  " + l)];

	static string Plural(int n, string one, string many) => n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

	static string LastUpdated(MarketplaceInfo marketplace) =>
		DateTimeOffset.TryParse(marketplace.LastUpdated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when)
			? when.ToLocalTime().ToString("M/d/yyyy", CultureInfo.InvariantCulture) : "never";

	/// <summary>"42s ago", "4m ago", "3h ago", "2d ago", as Claude Code writes it.</summary>
	static string Ago(string? iso)
	{
		if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
			return "never";
		var span = DateTimeOffset.UtcNow - when;
		return span.TotalSeconds < 60 ? $"{Math.Max(0, (int)span.TotalSeconds)}s ago"
			: span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes}m ago"
			: span.TotalHours < 24 ? $"{(int)span.TotalHours}h ago"
			: $"{(int)span.TotalDays}d ago";
	}

	static string LastUsedText(DateTimeOffset when)
	{
		var days = (DateTime.Now.Date - when.ToLocalTime().Date).Days;
		return days <= 0 ? "last used today" : days == 1 ? "last used yesterday" : $"last used {days} days ago";
	}
}
