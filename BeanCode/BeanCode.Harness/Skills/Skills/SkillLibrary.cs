using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Skills;
using Microsoft.Extensions.AI;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BeanCode.Sdk;

/// <summary>Where a skill was found. The order is the order of precedence: when two skills have the same name, the earlier source wins.</summary>
public enum SkillSource
{
	/// <summary>Embedded in BeanCode.</summary>
	BuiltIn,
	/// <summary>A plugin's <c>skills/</c> or <c>commands/</c>: the name is <c>PLUGIN:NAME</c>.</summary>
	Plugin,
	/// <summary>The person's own folder, <c>~/.beancode/skills</c>.</summary>
	User,
	/// <summary><c>.beancode/skills</c> of the workspace or of a folder above it (up to the root of the git repository), or of a folder below it that the agent worked in.</summary>
	Project,
	/// <summary>A command file: <c>.beancode/commands/**/*.md</c> of the project or of the person.</summary>
	Command,
	/// <summary>The workspace's <c>skills</c> folder, where earlier versions kept skills.</summary>
	Legacy,
}

/// <param name="Name">The name the skill is started by (<c>/name</c>, the Skill tool): the skill's folder name, or the file name for a command or an older flat file.</param>
/// <param name="Description">What it does and when to use it, shown in the lists.</param>
/// <param name="BuiltIn">True for a skill embedded in BeanCode.</param>
/// <param name="Steps">Optional "steps:" line: the stages the plan card shows while the skill runs.</param>
/// <param name="AdvanceOn">Optional "advance:" line: the tool whose successful call finishes one stage.</param>
/// <param name="Tools">Optional "tools:" line: the only tools the skill's run is given (so a small model does not have to find them).</param>
/// <param name="Triggers">Optional "triggers:" line: phrases that start the skill when they appear in a chat message, without a slash.</param>
public sealed record Skill(string Name, string Description, bool BuiltIn, IReadOnlyList<string>? Steps = null, string? AdvanceOn = null,
	IReadOnlyList<string>? Tools = null, IReadOnlyList<string>? Triggers = null)
{
	/// <summary>The <c>name:</c> of the front matter, shown next to the name when it differs; null when there is none.</summary>
	public string? DisplayName { get; init; }

	/// <summary><c>when_to_use:</c>: when the model should use the skill. It follows the description in the model's list.</summary>
	public string? WhenToUse { get; init; }

	/// <summary><c>argument-hint:</c>: what to type after <c>/name</c>, shown by the command suggestions.</summary>
	public string? ArgumentHint { get; init; }

	/// <summary><c>arguments:</c>: names for the arguments, usable as <c>$name</c> in the text.</summary>
	public IReadOnlyList<string> ArgumentNames { get; init; } = [];

	/// <summary><c>allowed-tools:</c>: tools (and rules such as <c>Bash(git status:*)</c>) that run without asking while the skill runs.</summary>
	public IReadOnlyList<string> AllowedTools { get; init; } = [];

	/// <summary><c>disallowed-tools:</c>: tools the model may not use while the skill runs.</summary>
	public IReadOnlyList<string> DisallowedTools { get; init; } = [];

	/// <summary><c>disable-model-invocation: true</c>: only the person can start it with <c>/name</c>; the model is not told about it.</summary>
	public bool DisableModelInvocation { get; init; }

	/// <summary><c>user-invocable: false</c>: hidden from the person's commands; only the model can start it.</summary>
	public bool UserInvocable { get; init; } = true;

	/// <summary><c>model:</c>: the model the skill runs on, when it runs as a helper (<c>context: fork</c>).</summary>
	public string? Model { get; init; }

	/// <summary><c>context:</c>: <c>fork</c> runs the skill in a helper agent; anything else runs it in the conversation.</summary>
	public string? Context { get; init; }

	/// <summary><c>agent:</c>: the helper type for <c>context: fork</c>.</summary>
	public string? Agent { get; init; }

	/// <summary><c>paths:</c>: globs; the skill is offered only after the agent touched a matching file.</summary>
	public IReadOnlyList<string> Paths { get; init; } = [];

	/// <summary>Where the skill was found.</summary>
	public SkillSource Source { get; init; }

	/// <summary>The skill's file (its <c>SKILL.md</c>, or the command or older flat file); null for a built-in skill.</summary>
	public string? FilePath { get; init; }

	/// <summary>The skill's own folder (the folder of its <c>SKILL.md</c>); null for a built-in skill or a single file.</summary>
	public string? Directory { get; init; }

	/// <summary>The plugin the skill comes from (<c>NAME@MARKETPLACE</c>); null when it is not a plugin's.</summary>
	public string? PluginId { get; init; }

	/// <summary>The folder of the plugin the skill comes from (<c>${CLAUDE_PLUGIN_ROOT}</c>); null when it is not a plugin's.</summary>
	public string? PluginRoot { get; init; }

	/// <summary>The data folder of the plugin the skill comes from (<c>${CLAUDE_PLUGIN_DATA}</c>); null when it is not a plugin's.</summary>
	public string? PluginData { get; init; }

	/// <summary>
	/// True when the model must ask before it runs the skill, as Claude Code asks "Execute skill": the skill declares <c>allowed-tools</c>,
	/// <c>disallowed-tools</c>, <c>hooks</c> or <c>shell</c>, which change what runs without the person's approval.
	/// </summary>
	public bool NeedsConfirmation { get; init; }
}

/// <summary>
/// Where a host's agent looks for skills. With none set (<see cref="AgentClientOptions.SkillSources"/> null) only the built-in skills and the
/// workspace's <c>skills</c> folder are read, as in earlier versions.
/// </summary>
public sealed record SkillSourcesOptions
{
	/// <summary>
	/// The person's BeanCode folder (normally <c>~/.beancode</c>): its <c>skills</c> and <c>commands</c> folders are read for every project, trusted or not.
	/// Usage counts are kept there too (<c>skill-usage.json</c>). Null: no folder of the person's.
	/// </summary>
	public string? UserDirectory { get; init; }

	/// <summary>
	/// Read the project's skills: <c>.beancode/skills</c> and <c>.beancode/commands</c> in the workspace and in the folders above it up to the root of the
	/// git repository, and in folders below it once the agent works there. They are repository content the model follows, so a host turns this on
	/// only for a folder the person trusts.
	/// </summary>
	public bool ProjectSkills { get; init; }

	/// <summary>Read the workspace's <c>skills</c> folder, where earlier versions kept skills (lowest precedence). It is repository content too.</summary>
	public bool LegacyWorkspaceFolder { get; init; }
}

/// <summary>
/// Task instructions the model loads on demand with Skill, so they cost context only when used, like Claude Code's skills. A skill is a folder with a
/// <c>SKILL.md</c> (front matter between "---" lines, then the instructions) and any files it needs next to it. They are read, in this order of
/// precedence, from the built-in skills, the person's folder, the project's <c>.beancode/skills</c> (nearest folder first), command files, and the
/// workspace's older <c>skills</c> folder; <see cref="SkillSourcesOptions"/> says which of these a host reads. The folders are read again whenever
/// the skills are listed, so a skill added during a conversation is there at once.
/// </summary>
public sealed class SkillLibrary
{
	const string ResourcePrefix = "BeanCode.Harness.Skills.";
	const int MaxFileBytes = 1_000_000;
	const int MaxNameLength = 256;

	readonly Workspace _workspace;
	readonly SkillSourcesOptions _sources;
	readonly Dictionary<string, (Skill Skill, string Body)> _builtIn = new(StringComparer.OrdinalIgnoreCase);
	readonly Dictionary<string, (DateTime Written, long Length, Entry? Entry)> _files = new(StringComparer.Ordinal);
	readonly List<string> _nestedFolders = [];
	readonly HashSet<string> _visitedFolders = new(StringComparer.Ordinal);
	readonly HashSet<string> _activated = new(StringComparer.OrdinalIgnoreCase);
	readonly HashSet<string> _announced = new(StringComparer.OrdinalIgnoreCase);
	readonly object _gate = new();
	Task? _loading;
	Snapshot _snapshot = new([], [], []);

	/// <summary>A library with the earlier behaviour: the built-in skills and the workspace's <c>skills</c> folder.</summary>
	public SkillLibrary(Workspace workspace) : this(workspace, null)
	{
	}

	/// <summary>A library that reads the folders <paramref name="sources"/> names; null reads the built-in skills and the workspace's <c>skills</c> folder.</summary>
	public SkillLibrary(Workspace workspace, SkillSourcesOptions? sources)
	{
		_workspace = workspace;
		_sources = sources ?? new SkillSourcesOptions { LegacyWorkspaceFolder = true };
		Usage = new SkillUsage(_sources.UserDirectory is { Length: > 0 } dir ? Path.Combine(dir, "skill-usage.json") : null);
	}

	/// <summary>The workspace's older skills folder.</summary>
	public string Folder => Path.Combine(_workspace.Root, "skills");

	/// <summary>The project's skills folder: <c>.beancode/skills</c> in the workspace.</summary>
	public string ProjectFolder => Path.Combine(_workspace.Root, ".beancode", "skills");

	/// <summary>The person's skills folder (<c>skills</c> in <see cref="SkillSourcesOptions.UserDirectory"/>); null when there is none.</summary>
	public string? UserFolder => _sources.UserDirectory is { Length: > 0 } dir ? Path.Combine(dir, "skills") : null;

	/// <summary>Where the skills are read from.</summary>
	public SkillSourcesOptions Sources => _sources;

	/// <summary>The plugins that are on: their <c>skills/</c> and <c>commands/</c> are read too, named <c>PLUGIN:NAME</c>. Null: none.</summary>
	internal Func<IReadOnlyList<BeanCode.Harness.Skills.Plugins.LoadedPlugin>>? Plugins { get; set; }

	/// <summary>How often each skill was used, for the order of the model's list when it does not fit.</summary>
	internal SkillUsage Usage { get; }

	public Task EnsureLoadedAsync() => _loading ??= LoadBuiltInAsync();

	/// <summary>Every skill that can be started, in order of precedence. A skill with <c>paths:</c> is listed only once a matching file was touched.</summary>
	public IReadOnlyList<Skill> List() => [.. Refresh().Skills.Where(e => e.Skill.Paths.Count == 0 || IsActivated(e.Skill)).Select(e => e.Skill)];

	/// <summary>Skills that were found but not used because a skill earlier in the order has the same name, with the one that won.</summary>
	public IReadOnlyList<(Skill Hidden, Skill Winner)> Shadowed() => Refresh().Shadowed;

	/// <summary>Problems found while reading the folders: a file too large, a name that is not allowed, front matter that could not be read.</summary>
	public IReadOnlyList<string> Warnings() => Refresh().Warnings;

	/// <summary>The skill one of whose <c>triggers:</c> phrases is in the message, or null. Case does not matter.</summary>
	public Skill? MatchTrigger(string text)
	{
		var lower = text.ToLowerInvariant();
		return List().FirstOrDefault(skill => skill.Triggers?.Any(t => lower.Contains(t.ToLowerInvariant())) == true);
	}

	/// <summary>The skill and its instructions (the text after the front matter), or null when there is none by that name. Case does not matter.</summary>
	public (Skill Skill, string Body)? Find(string name)
	{
		var wanted = name.Trim().TrimStart('/');
		foreach (var entry in Refresh().Skills)
			if (entry.Skill.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
				return (entry.Skill, entry.Body);
		return null;
	}

	/// <summary>The instructions of a skill, or null when there is none by that name.</summary>
	public string? Load(string name) => Find(name)?.Body;

	/// <summary>
	/// Writes a new skill as a folder with a <c>SKILL.md</c>: in the project's <c>.beancode/skills</c> when project skills are read, otherwise in the
	/// workspace's older <c>skills</c> folder when that is read. Returns the path of the <c>SKILL.md</c>.
	/// </summary>
	public string Save(string name, string description, string instructions, bool overwrite)
	{
		var safe = SafeName(name);
		if (_builtIn.ContainsKey(safe))
			throw new ToolArgumentException($"'{safe}' is a built-in skill; choose another name");
		var root = _sources.ProjectSkills ? ProjectFolder
			: _sources.LegacyWorkspaceFolder ? Folder
			: throw new ToolArgumentException("this folder is not trusted, so a skill saved in it would not be loaded");
		var folder = Path.Combine(root, safe);
		var path = Path.Combine(folder, "SKILL.md");
		if (!overwrite && (File.Exists(path) || File.Exists(Path.Combine(root, safe + ".md")) || Find(safe) is not null))
			throw new ToolArgumentException($"a skill named '{safe}' already exists");
		System.IO.Directory.CreateDirectory(folder);
		var steps = OneStepPerLine(instructions.Trim());
		var text = new StringBuilder("---\n")
			.Append($"name: {safe}\n")
			.Append($"description: {Quote(description.ReplaceLineEndings(" ").Trim())}\n");
		// The tools the steps name are the only ones the run needs. Giving exactly those saves a small model from searching for
		// tools and loading heavy ones (a run that loaded WebFetch for a Write-only skill ran out of context).
		if (NamedTools(steps) is { Count: > 0 } named)
			text.Append($"tools: {string.Join(" | ", named)}\n");
		text.Append("---\n")
			.Append(steps)
			.Append('\n');
		File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
		return path;
	}

	static readonly string[] NameableTools = ["WebSearch", "WebFetch", "Write", "Read", "Edit", "Glob", "Grep", "get_datetime", "remember", "recall"];

	// Tool names written as such in the steps (whole words, exact case: "Write", not "writes"), and Write when a step says to
	// save something to a file in words ("Save the items to a file named x.txt"): a small model often leaves the tool name out.
	static List<string> NamedTools(string steps)
	{
		var tools = NameableTools.Where(t => Regex.IsMatch(steps, $@"(?<![A-Za-z_]){t}(?![A-Za-z_])")).ToList();
		if (!tools.Contains("Write") && Regex.IsMatch(steps, @"\b(save|write|store)\b[^.\n]*\b(file|\w+\.(md|txt|csv|json))\b", RegexOptions.IgnoreCase))
			tools.Add("Write");
		return tools;
	}

	// A small model often writes "1. a. 2. b. 3. c." on one line: a step per line reads better, for people and for the next run.
	static string OneStepPerLine(string text) =>
		text.Contains('\n') || !text.StartsWith("1.", StringComparison.Ordinal)
			? text
			: Regex.Replace(text, @"(?<=\S)[ \t]+(?=\d{1,2}[.)]\s)", "\n");

	static string Quote(string value) =>
		value.Length > 0 && (value.IndexOfAny(['"', '\'', '[', '{', '|', '>', '#', '&', '*', '!', '%', '@', '`']) == 0 || value.Contains(": ", StringComparison.Ordinal))
			? "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
			: value;

	/// <summary>
	/// Deletes a skill that BeanCode saves: one in a <c>.beancode/skills</c> folder (the project's or the person's) or in the older <c>skills</c> folder.
	/// A built-in skill, a command file and a skill folder that is a link to somewhere else are not deleted; <paramref name="reason"/> says why.
	/// </summary>
	public bool Delete(string name, out string? reason)
	{
		reason = null;
		if (Find(name) is not { } found)
			return false;
		var skill = found.Skill;
		if (skill.BuiltIn || skill.FilePath is null)
		{
			reason = "built-in skills cannot be deleted";
			return false;
		}
		if (skill.Source == SkillSource.Plugin)
		{
			reason = $"it belongs to the plugin {skill.PluginId}; turn the plugin off or uninstall it (beancode plugin disable {skill.PluginId})";
			return false;
		}
		if (skill.Source == SkillSource.Command)
		{
			reason = $"it is a command file; delete {skill.FilePath} yourself";
			return false;
		}
		if (skill.Directory is { } folder)
		{
			if (new DirectoryInfo(folder).LinkTarget is not null)
			{
				reason = $"its folder is a link to another place; remove the link {folder} yourself";
				return false;
			}
			System.IO.Directory.Delete(folder, recursive: true);
		}
		else
			File.Delete(skill.FilePath);
		return true;
	}

	/// <summary>Deletes a skill BeanCode saved (see <see cref="Delete(string, out string?)"/>).</summary>
	public bool Delete(string name) => Delete(name, out _);

	/// <summary>Records that a skill was started, for the order of the model's list.</summary>
	public void RecordUse(string name)
	{
		Usage.Record(name);
		if (Find(name)?.Skill.PluginId is { } plugin)
			PluginUsed?.Invoke(plugin);
	}

	/// <summary>Raised when a plugin's skill or command starts, with the plugin's id (<c>NAME@MARKETPLACE</c>).</summary>
	public event Action<string>? PluginUsed;

	/// <summary>Adds the tokens of a prompt a skill ran in, for the "7d tokens" of the plugin screen's Stats tab.</summary>
	public void RecordTokens(string name, long tokens) => Usage.AddTokens(name, tokens);

	/// <summary>
	/// Where a skill comes from, as Claude Code's skill usage report names it: <c>userSettings</c> (the person's folders), <c>projectSettings</c>
	/// (the project's), the plugin's name, or <c>builtin</c>.
	/// </summary>
	public string SourceName(Skill skill) => skill.Source switch
	{
		SkillSource.BuiltIn => "builtin",
		SkillSource.Plugin => skill.PluginId is { } id && id.Contains('@') ? id[..id.LastIndexOf('@')] : skill.PluginId ?? "plugin",
		SkillSource.User => "userSettings",
		SkillSource.Command when _sources.UserDirectory is { Length: > 0 } user && skill.FilePath is { } path
			&& Path.GetFullPath(path).StartsWith(Path.GetFullPath(user) + Path.DirectorySeparatorChar, StringComparison.Ordinal) => "userSettings",
		_ => "projectSettings",
	};

	/// <summary>
	/// What the agent learns when a tool touched <paramref name="file"/>: skills in <c>.beancode/skills</c> of folders between the workspace and the file,
	/// and skills whose <c>paths:</c> match the file. Each is told once a session. Null when there is nothing new.
	/// </summary>
	public string? OnFileTouched(string file)
	{
		if (!_sources.ProjectSkills || string.IsNullOrWhiteSpace(file))
			return null;
		string full;
		try
		{
			full = Path.GetFullPath(file);
		}
		catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
		{
			return null;
		}
		var root = Path.TrimEndingDirectorySeparator(_workspace.Root);
		if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
			return null;
		var discovered = new List<(string Folder, List<string> Names)>();
		lock (_gate)
		{
			var folders = new List<string>();
			for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
				folders.Add(dir);
			folders.Reverse();
			foreach (var folder in folders)
			{
				if (!_visitedFolders.Add(folder))
					continue;
				var skills = Path.Combine(folder, ".beancode", "skills");
				if (System.IO.Directory.Exists(skills) && !_nestedFolders.Contains(skills))
				{
					_nestedFolders.Add(skills);
					discovered.Add((folder, []));
				}
			}
			_snapshotKey = null;
		}
		var snapshot = Refresh();
		var text = new StringBuilder();
		foreach (var (folder, names) in discovered)
		{
			var skillsFolder = Path.Combine(folder, ".beancode", "skills");
			foreach (var entry in snapshot.Skills.Where(e => e.Skill.FilePath?.StartsWith(skillsFolder + Path.DirectorySeparatorChar, StringComparison.Ordinal) == true))
				if (_announced.Add(entry.Skill.Name))
					names.Add(entry.Skill.Name);
			if (names.Count > 0)
				text.Append($"New skills discovered in {Path.GetRelativePath(root, folder).Replace('\\', '/')}, now available via the Skill tool:\n").Append(string.Join('\n', names.Select(n => "- " + n))).Append('\n');
		}
		var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
		var activated = new List<string>();
		foreach (var entry in snapshot.Skills.Where(e => e.Skill.Paths.Count > 0 && !IsActivated(e.Skill)))
		{
			if (entry.Skill.Paths.Any(p => GlobMatches(p, relative)))
			{
				lock (_gate)
					_activated.Add(entry.Skill.Name);
				activated.Add(entry.Skill.Name);
			}
		}
		if (activated.Count > 0)
			text.Append("Skills for files like this one are now available via the Skill tool:\n").Append(string.Join('\n', activated.Select(n => "- " + n))).Append('\n');
		return text.Length == 0 ? null : text.ToString().TrimEnd();
	}

	/// <summary>Forgets which folders below the workspace were found and which <c>paths:</c> skills were switched on (a new conversation).</summary>
	public void ResetDiscovered()
	{
		lock (_gate)
		{
			_nestedFolders.Clear();
			_visitedFolders.Clear();
			_activated.Clear();
			_announced.Clear();
			_snapshotKey = null;
		}
	}

	bool IsActivated(Skill skill)
	{
		lock (_gate)
			return _activated.Contains(skill.Name);
	}

	static string SafeName(string name)
	{
		var cleaned = new string([.. name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-')]).Trim('-');
		while (cleaned.Contains("--", StringComparison.Ordinal))
			cleaned = cleaned.Replace("--", "-", StringComparison.Ordinal);
		if (cleaned.Length == 0)
			throw new ToolArgumentException("the skill name needs letters or digits");
		return cleaned.Length > 40 ? cleaned[..40].TrimEnd('-') : cleaned;
	}

	// ---- reading the folders ----

	sealed record Entry(Skill Skill, string Body, string RealPath, string? Warning);

	sealed record Snapshot(IReadOnlyList<Entry> Skills, IReadOnlyList<(Skill Hidden, Skill Winner)> Shadowed, IReadOnlyList<string> Warnings);

	string? _snapshotKey;

	/// <summary>The folders to read, in order of precedence, with the source each one gives.</summary>
	List<(string Folder, SkillSource Source, bool Commands)> Folders()
	{
		var folders = new List<(string, SkillSource, bool)>();
		// BEANCODE_DISABLE_SKILLS=1 leaves only the built-in skills.
		if (SkillsOff())
			return folders;
		if (UserFolder is { } user)
			folders.Add((user, SkillSource.User, false));
		if (_sources.ProjectSkills)
		{
			foreach (var dir in ProjectChain())
				folders.Add((Path.Combine(dir, ".beancode", "skills"), SkillSource.Project, false));
			lock (_gate)
				folders.AddRange(_nestedFolders.Select(n => (n, SkillSource.Project, false)));
			foreach (var dir in ProjectChain())
				folders.Add((Path.Combine(dir, ".beancode", "commands"), SkillSource.Command, true));
		}
		if (_sources.UserDirectory is { Length: > 0 } home)
			folders.Add((Path.Combine(home, "commands"), SkillSource.Command, true));
		if (_sources.LegacyWorkspaceFolder)
			folders.Add((Folder, SkillSource.Legacy, false));
		return folders;
	}

	static bool SkillsOff() => Environment.GetEnvironmentVariable("BEANCODE_DISABLE_SKILLS")?.Trim().ToLowerInvariant() is "1" or "true" or "yes";

	/// <summary>
	/// The skill and command files of a plugin with the names they are started by: <c>PLUGIN:SKILL</c> for <c>skills/SKILL/SKILL.md</c>,
	/// <c>PLUGIN:NAME</c> for <c>commands/NAME.md</c> (<c>PLUGIN:SUB:NAME</c> in a subfolder).
	/// </summary>
	static IEnumerable<(string Path, string Name, string? Directory)> PluginFiles(BeanCode.Harness.Skills.Plugins.LoadedPlugin plugin)
	{
		var found = new List<(string, string, string?)>();
		var prefix = plugin.Name + ":";
		static string? SkillFile(string dir)
		{
			try
			{
				return System.IO.Directory.EnumerateFiles(dir, "*.md").FirstOrDefault(f => Path.GetFileName(f).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase));
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				return null;
			}
		}
		try
		{
			var components = plugin.Components;
			foreach (var folder in components.SkillFolders.Where(System.IO.Directory.Exists))
				foreach (var dir in System.IO.Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
					if (!Path.GetFileName(dir).StartsWith('.') && SkillFile(dir) is { } main)
						found.Add((main, prefix + Path.GetFileName(dir), dir));
			foreach (var dir in components.SingleSkills)
				if (SkillFile(dir) is { } main)
					found.Add((main, prefix + Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)), dir));
			foreach (var folder in components.CommandFolders.Where(System.IO.Directory.Exists))
				foreach (var file in System.IO.Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
				{
					var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
					if (relative.Split('/').Any(part => part.StartsWith('.')))
						continue;
					var isSkill = Path.GetFileName(file).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);
					var name = isSkill ? Path.GetDirectoryName(relative)?.Replace('/', ':') ?? "" : relative[..^3].Replace('/', ':');
					if (name.Length > 0)
						found.Add((file, prefix + name, isSkill ? Path.GetDirectoryName(file) : null));
				}
			foreach (var file in components.CommandFiles.Where(File.Exists))
				found.Add((file, prefix + Path.GetFileNameWithoutExtension(file), null));
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
		{
		}
		return found;
	}

	/// <summary>The workspace and the folders above it, nearest first, up to the root of its git repository (or, with none, up to but not including the home folder).</summary>
	IEnumerable<string> ProjectChain()
	{
		var home = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
		var root = GitRoot(_workspace.Root);
		for (var dir = Path.TrimEndingDirectorySeparator(_workspace.Root); dir is not null; dir = Path.GetDirectoryName(dir))
		{
			if (dir == home && dir != _workspace.Root)
				yield break;
			yield return dir;
			if (root is not null && dir == root)
				yield break;
			if (Path.GetPathRoot(dir) == dir)
				yield break;
		}
	}

	/// <summary>The nearest folder at or above <paramref name="start"/> that has a <c>.git</c> folder or file (a worktree or submodule); null when there is none.</summary>
	static string? GitRoot(string start)
	{
		for (var dir = Path.TrimEndingDirectorySeparator(start); dir is not null; dir = Path.GetDirectoryName(dir))
		{
			var git = Path.Combine(dir, ".git");
			if (System.IO.Directory.Exists(git) || File.Exists(git))
				return dir;
		}
		return null;
	}

	Snapshot Refresh()
	{
		var folders = Folders();
		var files = new List<(string Path, string Name, SkillSource Source, string? Directory)>();
		var warnings = new List<string>();
		var owners = new Dictionary<string, BeanCode.Harness.Skills.Plugins.LoadedPlugin>(StringComparer.Ordinal);
		// The plugins' skills and commands come first after the built-in ones; their names carry the plugin's name, so they rarely meet others.
		if (!SkillsOff())
			foreach (var plugin in Plugins?.Invoke() ?? [])
				foreach (var (path, name, directory) in PluginFiles(plugin))
				{
					files.Add((path, name, SkillSource.Plugin, directory));
					owners.TryAdd(path, plugin);
				}
		foreach (var (folder, source, commands) in folders)
		{
			try
			{
				if (!System.IO.Directory.Exists(folder))
					continue;
				if (commands)
					foreach (var file in System.IO.Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
					{
						var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
						if (relative.Split('/').Any(part => part.StartsWith('.')))
							continue;
						var isSkill = Path.GetFileName(file).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);
						var name = isSkill ? Path.GetDirectoryName(relative)?.Replace('/', ':') ?? "" : relative[..^3].Replace('/', ':');
						if (name.Length > 0)
							files.Add((file, name, source, isSkill ? Path.GetDirectoryName(file) : null));
					}
				else
				{
					foreach (var dir in System.IO.Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
					{
						var name = Path.GetFileName(dir);
						if (name.StartsWith('.'))
							continue;
						var main = System.IO.Directory.EnumerateFiles(dir, "*.md").FirstOrDefault(f => Path.GetFileName(f).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase));
						if (main is not null)
							files.Add((main, name, source, dir));
					}
					// The older folder also kept skills as single files.
					if (source == SkillSource.Legacy)
						foreach (var file in System.IO.Directory.EnumerateFiles(folder, "*.md").Order(StringComparer.Ordinal))
							files.Add((file, Path.GetFileNameWithoutExtension(file), source, null));
				}
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
			{
			}
		}

		var key = string.Join('\n', files.Select(f => f.Name + "|" + f.Path + "|" + Stamp(f.Path)));
		lock (_gate)
		{
			if (key == _snapshotKey)
				return _snapshot;
		}

		var entries = new List<Entry>(_builtIn.Values.Select(b => new Entry(b.Skill, b.Body, "builtin:" + b.Skill.Name, null)));
		var shadowed = new List<(Skill, Skill)>();
		var realPaths = new HashSet<string>(StringComparer.Ordinal);
		foreach (var (path, name, source, directory) in files)
		{
			var entry = ReadFile(path, name, source, directory);
			if (entry is null)
				continue;
			if (owners.TryGetValue(path, out var owner) && entry.Warning is null)
				entry = entry with { Skill = entry.Skill with { PluginId = owner.Id, PluginRoot = owner.Root, PluginData = owner.DataFolder } };
			if (entry.Warning is { } warning)
				warnings.Add(warning);
			if (entry.RealPath.StartsWith(SkippedMark, StringComparison.Ordinal) || !realPaths.Add(entry.RealPath))
				continue;
			if (entries.FirstOrDefault(e => e.Skill.Name.Equals(entry.Skill.Name, StringComparison.OrdinalIgnoreCase)) is { } winner)
			{
				shadowed.Add((entry.Skill, winner.Skill));
				continue;
			}
			entries.Add(entry);
		}
		var legacy = entries.Count(e => e.Skill.Source == SkillSource.Legacy);
		if (legacy > 0)
			warnings.Add($"{legacy} skill(s) are in the workspace's skills folder, which is read only for older setups; move them to .beancode/skills.");
		var snapshot = new Snapshot(entries, shadowed, warnings);
		lock (_gate)
		{
			_snapshot = snapshot;
			_snapshotKey = key;
		}
		return snapshot;
	}

	static string Stamp(string path)
	{
		try
		{
			var info = new FileInfo(path);
			return info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + ":" + info.Length.ToString(CultureInfo.InvariantCulture);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return "?";
		}
	}

	Entry? ReadFile(string path, string name, SkillSource source, string? directory)
	{
		FileInfo info;
		try
		{
			info = new FileInfo(path);
			if (!info.Exists)
				return null;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return null;
		}
		lock (_gate)
		{
			if (_files.TryGetValue(name + "|" + path, out var cached) && cached.Written == info.LastWriteTimeUtc && cached.Length == info.Length)
				return cached.Entry;
		}
		Entry? entry;
		if (NameProblem(name) is { } problem)
			entry = Skipped(path, problem);
		else if (info.Length > MaxFileBytes)
			entry = Skipped(path, $"{info.Length:N0} bytes is more than the {MaxFileBytes:N0} a skill file may have");
		else
		{
			try
			{
				var parsed = Parse(File.ReadAllText(path), name, builtIn: false);
				var skill = parsed.Skill with { Source = source, FilePath = path, Directory = directory };
				entry = new Entry(skill, parsed.Body, RealPath(path, directory), parsed.Error is { } error ? $"The front matter of {path} could not be read and was ignored: {error}" : null);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				entry = null;
			}
		}
		lock (_gate)
			_files[name + "|" + path] = (info.LastWriteTimeUtc, info.Length, entry);
		return entry;
	}

	/// <summary>A file that is not a skill but is reported in the warnings (Refresh never adds it).</summary>
	static Entry Skipped(string path, string why) => new(new Skill("", "", false), "", SkippedMark + path, $"Skipped {path}: {why}");

	const string SkippedMark = "skipped:";

	static string RealPath(string path, string? directory)
	{
		try
		{
			var folder = directory is not null && new DirectoryInfo(directory).ResolveLinkTarget(true) is { } target ? target.FullName : directory;
			var file = folder is not null ? Path.Combine(folder, Path.GetFileName(path)) : path;
			return new FileInfo(file).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(file);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return Path.GetFullPath(path);
		}
	}

	/// <summary>Why a name cannot be a skill's name, as in Claude Code; null when it can.</summary>
	internal static string? NameProblem(string name)
	{
		if (name.Length == 0)
			return "the name is empty";
		if (name.Length > MaxNameLength)
			return $"the name is longer than {MaxNameLength} characters";
		if (name.Contains("  ", StringComparison.Ordinal) || name.StartsWith(':') || name.EndsWith(':') || name.Contains(": ", StringComparison.Ordinal) || name.Contains(" :", StringComparison.Ordinal))
			return "the name has a double space or a colon next to a space or at an end";
		foreach (var rune in name.EnumerateRunes())
		{
			var category = Rune.GetUnicodeCategory(rune);
			if (rune.Value is '<' or '>' || Rune.IsControl(rune) || category is UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
				or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || (category == UnicodeCategory.SpaceSeparator && rune.Value != ' '))
				return "a name may not hold hidden, direction-changing or blank-like characters, < or >, or be over 256 characters";
		}
		return null;
	}

	/// <summary>A simple glob: <c>**</c> any folders, <c>*</c> anything but <c>/</c>, <c>?</c> one character. A pattern without <c>/</c> matches the file name anywhere.</summary>
	static bool GlobMatches(string pattern, string relativePath)
	{
		pattern = pattern.Trim().Replace('\\', '/').TrimStart('/');
		if (pattern.StartsWith("./", StringComparison.Ordinal))
			pattern = pattern[2..];
		if (pattern.Length == 0)
			return false;
		var target = pattern.Contains('/') ? relativePath : relativePath[(relativePath.LastIndexOf('/') + 1)..];
		var regex = new StringBuilder("^");
		for (var i = 0; i < pattern.Length; i++)
		{
			var c = pattern[i];
			if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
			{
				i++;
				if (i + 1 < pattern.Length && pattern[i + 1] == '/')
				{
					i++;
					regex.Append("(?:.*/)?");
				}
				else
					regex.Append(".*");
			}
			else if (c == '*')
				regex.Append("[^/]*");
			else if (c == '?')
				regex.Append("[^/]");
			else
				regex.Append(Regex.Escape(c.ToString()));
		}
		regex.Append('$');
		return Regex.IsMatch(target, regex.ToString(), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
	}

	// The built-in skills are embedded in this assembly (Skills/*.md), so they work on every platform.
	async Task LoadBuiltInAsync()
	{
		var assembly = typeof(SkillLibrary).Assembly;
		foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal)))
		{
			await using var stream = assembly.GetManifestResourceStream(resource);
			if (stream is null)
				continue;
			using var reader = new StreamReader(stream);
			var fallback = resource[ResourcePrefix.Length..^3];
			var text = await reader.ReadToEndAsync();
			var parsed = Parse(text, Frontmatter.Parse(text).String("name") is { Length: > 0 } named ? named : fallback, builtIn: true);
			lock (_gate)
			{
				_builtIn[parsed.Skill.Name] = (parsed.Skill with { Source = SkillSource.BuiltIn, DisplayName = null }, parsed.Body);
				_snapshotKey = null;
			}
		}
	}

	sealed record ParsedSkill(Skill Skill, string Body, string? Error);

	static ParsedSkill Parse(string text, string name, bool builtIn)
	{
		var front = Frontmatter.Parse(text);
		var body = front.Body;
		var description = front.String("description")?.Trim();
		if (string.IsNullOrWhiteSpace(description))
			description = FirstParagraph(body);
		var steps = front.List("steps", '|');
		var tools = front.List("tools", '|', ',')?.Select(ToolNames.Canonical).ToList();
		var skill = new Skill(name, description ?? "", builtIn,
			steps is { Count: > 0 } ? steps : null,
			front.String("advance") is { Length: > 0 } advance ? ToolNames.Canonical(advance.Trim()) : null,
			tools is { Count: > 0 } ? tools : null,
			front.List("triggers", '|') is { Count: > 0 } triggers ? triggers : null)
		{
			DisplayName = front.String("name") is { Length: > 0 } display && display.Trim().Length <= MaxNameLength && !display.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) ? display.Trim() : null,
			WhenToUse = front.String("when_to_use") is { Length: > 0 } when ? when.Trim() : null,
			ArgumentHint = front.String("argument-hint") is { Length: > 0 } hint ? hint.Trim() : null,
			ArgumentNames = front.List("arguments", ' ', ',')?.Where(a => a.Length is > 0 and <= 64 && !a.All(char.IsDigit)).Take(64).ToList() ?? [],
			AllowedTools = AllowedToolsList(front, "allowed-tools"),
			DisallowedTools = AllowedToolsList(front, "disallowed-tools") is { Count: > 0 } off ? off : AllowedToolsList(front, "disallowedTools"),
			DisableModelInvocation = front.Bool("disable-model-invocation") ?? false,
			UserInvocable = front.Bool("user-invocable") ?? true,
			Model = front.String("model") is { Length: > 0 } model ? model.Trim() : null,
			Context = front.String("context") is { Length: > 0 } context ? context.Trim().ToLowerInvariant() : null,
			Agent = front.String("agent") is { Length: > 0 } agent ? agent.Trim() : null,
			Paths = front.List("paths", ',') ?? [],
			NeedsConfirmation = front.HasValue("allowed-tools") || front.HasValue("disallowed-tools") || front.HasValue("disallowedTools") || front.HasValue("hooks") || front.HasValue("shell"),
		};
		return new ParsedSkill(skill, body, front.Error);
	}

	// allowed-tools: "Read, Write" or "Read Write" (the separator Claude Code's docs show both ways), or a YAML list. A rule keeps its spaces inside parentheses: "Bash(git status:*)".
	static IReadOnlyList<string> AllowedToolsList(Frontmatter front, string key)
	{
		if (front.Values.TryGetValue(key, out var value) && value is IReadOnlyList<string> list)
			return [.. list.Select(s => s.Trim()).Where(s => s.Length > 0)];
		if (front.String(key) is not { } text)
			return [];
		var items = new List<string>();
		var current = new StringBuilder();
		var depth = 0;
		foreach (var c in text)
		{
			if (c == '(')
				depth++;
			else if (c == ')' && depth > 0)
				depth--;
			if (depth == 0 && (c == ',' || char.IsWhiteSpace(c)))
			{
				if (current.ToString().Trim() is { Length: > 0 } item)
					items.Add(item);
				current.Clear();
				continue;
			}
			current.Append(c);
		}
		if (current.ToString().Trim() is { Length: > 0 } last)
			items.Add(last);
		return items;
	}

	/// <summary>The first paragraph of the text that is not a heading, on one line; null when there is none.</summary>
	static string? FirstParagraph(string body)
	{
		var lines = new List<string>();
		foreach (var raw in body.Split('\n'))
		{
			var line = raw.Trim();
			if (line.Length == 0)
			{
				if (lines.Count > 0)
					break;
				continue;
			}
			if (line.StartsWith('#') && lines.Count == 0)
				continue;
			lines.Add(line);
		}
		return lines.Count == 0 ? null : string.Join(' ', lines);
	}
}
