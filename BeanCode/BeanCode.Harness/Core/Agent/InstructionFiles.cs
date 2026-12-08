using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Permissions;

namespace BeanCode.Harness.Core.Agent;

/// <summary>Where an instruction file comes from, which decides how it is described to the model and who may exclude it.</summary>
internal enum InstructionKind
{
	/// <summary><c>~/.beancode/BEANCODE.md</c> and <c>~/.beancode/rules/</c>: the person's own files for every project.</summary>
	User,
	/// <summary><c>BEANCODE.md</c>, <c>.beancode/BEANCODE.md</c> and <c>.beancode/rules/</c> of the workspace or a folder above or below it.</summary>
	Project,
	/// <summary><c>BEANCODE.local.md</c>: the person's notes for one project, not committed.</summary>
	Local,
}

/// <summary>One file put in front of the model.</summary>
/// <param name="Parent">The file whose <c>@import</c> brought this one in; null for a file found by location.</param>
/// <param name="Paths">For a rule with a <c>paths:</c> list: the globs a touched file must match before it is shown.</param>
internal sealed record InstructionFile(string Path, InstructionKind Kind, string Content, string? Parent = null, IReadOnlyList<string>? Paths = null);

/// <summary>What <see cref="InstructionLoader"/> may read. Everything off by default, so a host that sets nothing loads nothing.</summary>
internal sealed record InstructionSettings
{
	/// <summary>The workspace folder.</summary>
	public required string Workspace { get; init; }

	/// <summary>The folder with the person's own <c>BEANCODE.md</c> and <c>rules/</c> (<c>~/.beancode</c>); null skips them.</summary>
	public string? UserDirectory { get; init; }

	/// <summary>Load the files of the workspace and the folders above and below it (the folder is trusted, or the host said so).</summary>
	public bool ProjectFiles { get; init; }

	/// <summary>A project's <c>@import</c> of a file outside the workspace is followed (the person allowed it for this project).</summary>
	public bool AllowExternalImports { get; init; }

	/// <summary>Globs or absolute paths of files never loaded (<c>beancodeMdExcludes</c>); they apply to user, project and local files.</summary>
	public IReadOnlyList<string> Excludes { get; init; } = [];
}

/// <summary>What was loaded at the start, and what was left out because it needs the person's approval.</summary>
/// <param name="Files">The files shown from the start, in prompt order.</param>
/// <param name="ConditionalRules">Rules with a <c>paths:</c> list, shown when a matching file is touched.</param>
/// <param name="BlockedExternalImports">Imports outside the workspace that were not followed.</param>
internal sealed record InstructionLoad(IReadOnlyList<InstructionFile> Files, IReadOnlyList<InstructionFile> ConditionalRules, IReadOnlyList<string> BlockedExternalImports);

/// <summary>
/// Finds the BEANCODE.md instruction files the way Claude Code finds CLAUDE.md: the person's own files, then every folder from just below the root of
/// the drive down to the workspace (each with <c>BEANCODE.md</c>, <c>.beancode/BEANCODE.md</c>, <c>.beancode/rules/</c> and <c>BEANCODE.local.md</c>),
/// and <c>@path</c> imports inside them, at most five files deep. Files in folders below the workspace are found later, by <see cref="NestedInstructions"/>.
/// </summary>
internal sealed partial class InstructionLoader(InstructionSettings settings)
{
	public const string FileName = "BEANCODE.md";
	public const string LocalFileName = "BEANCODE.local.md";
	public const string ConfigFolder = ".beancode";
	public const string RulesFolder = "rules";

	/// <summary>An import chain holds at most this many files, the first one included (Claude Code's limit).</summary>
	public const int MaxImportDepth = 5;

	// A file this large is not an instruction file; reading it would only fill the memory.
	const long MaxReadBytes = 4 * 1024 * 1024;

	public InstructionSettings Settings => settings;

	string WorkspaceRoot => Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Workspace));

	/// <summary>The files shown from the start of a session.</summary>
	public InstructionLoad Load()
	{
		var seen = new HashSet<string>(StringComparer.Ordinal);
		var files = new List<InstructionFile>();
		var conditional = new List<InstructionFile>();
		var blocked = new List<string>();
		if (settings.UserDirectory is { Length: > 0 } user)
		{
			AddFile(Path.Combine(user, FileName), InstructionKind.User, files, seen, blocked);
			AddRules(Path.Combine(user, RulesFolder), InstructionKind.User, files, conditional, seen, blocked);
		}
		if (settings.ProjectFiles)
			foreach (var folder in FoldersDownToWorkspace())
				AddFolder(folder, files, conditional, seen, blocked);
		return new InstructionLoad(files, conditional, [.. blocked.Distinct(StringComparer.Ordinal)]);
	}

	/// <summary>The files of one folder in prompt order: BEANCODE.md, .beancode/BEANCODE.md, the rules, BEANCODE.local.md.</summary>
	internal void AddFolder(string folder, List<InstructionFile> files, List<InstructionFile> conditional, HashSet<string> seen, List<string> blocked)
	{
		AddFile(Path.Combine(folder, FileName), InstructionKind.Project, files, seen, blocked);
		AddFile(Path.Combine(folder, ConfigFolder, FileName), InstructionKind.Project, files, seen, blocked);
		AddRules(Path.Combine(folder, ConfigFolder, RulesFolder), InstructionKind.Project, files, conditional, seen, blocked);
		AddFile(Path.Combine(folder, LocalFileName), InstructionKind.Local, files, seen, blocked);
	}

	/// <summary>Every folder from just below the root of the drive down to the workspace, the root itself left out (as Claude Code does).</summary>
	internal IEnumerable<string> FoldersDownToWorkspace()
	{
		var chain = new List<string>();
		for (var dir = WorkspaceRoot; dir is not null; dir = Path.GetDirectoryName(dir))
		{
			if (Path.GetPathRoot(dir) is { } root && Path.TrimEndingDirectorySeparator(root) == Path.TrimEndingDirectorySeparator(dir))
				break;
			chain.Add(dir);
		}
		chain.Reverse();
		return chain;
	}

	void AddFile(string path, InstructionKind kind, List<InstructionFile> files, HashSet<string> seen, List<string> blocked, string? parent = null, int depth = 0, IReadOnlyList<string>? paths = null)
	{
		if (depth >= MaxImportDepth || !File.Exists(path) || IsExcluded(path, kind))
			return;
		string real;
		try
		{
			real = RealPath(path);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return;
		}
		if (!seen.Add(real))
			return;
		// A link that leaves the workspace counts as an import from outside it.
		if (kind != InstructionKind.User && real != Path.GetFullPath(path) && !IsInsideWorkspace(real) && !settings.AllowExternalImports)
		{
			blocked.Add(real);
			return;
		}
		var text = Read(real);
		if (text is null)
			return;
		var (frontPaths, body) = SplitFrontMatter(text);
		paths ??= frontPaths;
		if (body.Trim().Length == 0)
			return;
		var file = new InstructionFile(path, kind, body.Trim(), parent, paths);
		files.Add(file);
		foreach (var import in Imports(body, path))
		{
			if (!IsInsideWorkspace(import) && kind != InstructionKind.User && !settings.AllowExternalImports)
			{
				if (File.Exists(import))
					blocked.Add(import);
				continue;
			}
			AddFile(import, kind, files, seen, blocked, path, depth + 1, paths);
		}
	}

	void AddRules(string folder, InstructionKind kind, List<InstructionFile> files, List<InstructionFile> conditional, HashSet<string> seen, List<string> blocked)
	{
		if (!Directory.Exists(folder) || IsExcluded(folder, kind))
			return;
		IEnumerable<string> rules;
		try
		{
			// Recursive, but a link to a folder is not followed, so a loop of links cannot run forever.
			rules = Directory.EnumerateFiles(folder, "*.md", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
				.Order(StringComparer.Ordinal).ToList();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return;
		}
		foreach (var rule in rules)
		{
			var found = new List<InstructionFile>();
			AddFile(rule, kind, found, seen, blocked);
			foreach (var file in found)
				(file.Paths is { Count: > 0 } ? conditional : files).Add(file);
		}
	}

	bool IsExcluded(string path, InstructionKind kind)
	{
		if (settings.Excludes.Count == 0)
			return false;
		var full = Path.GetFullPath(path);
		foreach (var pattern in settings.Excludes)
		{
			var p = pattern.Trim();
			if (p.Length == 0)
				continue;
			if (p.StartsWith("~/", StringComparison.Ordinal))
				p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p[2..]);
			if (string.Equals(Path.TrimEndingDirectorySeparator(p), full, StringComparison.Ordinal) || GlobMatcher.IsMatch(p, full))
				return true;
		}
		return false;
	}

	internal bool IsInsideWorkspace(string path)
	{
		var full = Path.GetFullPath(path);
		var root = WorkspaceRoot;
		return full == root || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
	}

	static string RealPath(string path)
	{
		var info = new FileInfo(path);
		return info.LinkTarget is null ? info.FullName : info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
	}

	static string? Read(string path)
	{
		try
		{
			var info = new FileInfo(path);
			if (!info.Exists || info.Length > MaxReadBytes || path.StartsWith("/dev/", StringComparison.Ordinal) || path.StartsWith("/proc/", StringComparison.Ordinal))
				return null;
			return File.ReadAllText(path, new UTF8Encoding(false)).Replace("\r\n", "\n");
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	/// <summary>A <c>paths:</c> list in front matter (one line of comma-separated globs, or "- glob" lines), and the text without the front matter.</summary>
	internal static (IReadOnlyList<string>? Paths, string Body) SplitFrontMatter(string text)
	{
		if (!text.StartsWith("---\n", StringComparison.Ordinal))
			return (null, text);
		var end = text.IndexOf("\n---", 4, StringComparison.Ordinal);
		if (end < 0)
			return (null, text);
		var after = text.IndexOf('\n', end + 4);
		var body = after < 0 ? "" : text[(after + 1)..];
		List<string>? paths = null;
		var inPaths = false;
		foreach (var raw in text[4..end].Split('\n'))
		{
			var line = raw.TrimEnd();
			if (line.StartsWith("paths:", StringComparison.Ordinal))
			{
				paths = [];
				inPaths = true;
				var inline = line["paths:".Length..].Trim().Trim('[', ']');
				paths.AddRange(inline.Split(',').Select(Unquote).Where(p => p.Length > 0));
			}
			else if (inPaths && line.TrimStart().StartsWith("- ", StringComparison.Ordinal))
				paths!.Add(Unquote(line.TrimStart()[2..]));
			else if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
				inPaths = false;
		}
		return (paths is { Count: > 0 } ? paths : null, body);

		static string Unquote(string s) => s.Trim().Trim('"', '\'').Trim();
	}

	/// <summary>
	/// The files a text imports with <c>@path</c>: a relative path is taken from the importing file's folder; <c>~/</c> and absolute paths are allowed.
	/// An <c>@</c> inside a code span, a fenced code block or an HTML comment is not an import, and neither is one inside a word (an e-mail address).
	/// </summary>
	internal static IEnumerable<string> Imports(string text, string fromFile)
	{
		var folder = Path.GetDirectoryName(Path.GetFullPath(fromFile))!;
		var plain = HtmlComment().Replace(FencedBlock().Replace(text, ""), "");
		plain = CodeSpan().Replace(plain, "");
		foreach (Match m in ImportToken().Matches(plain))
		{
			var raw = m.Groups[1].Value.Replace("\\ ", " ").TrimEnd('.', ',', ';', ':', ')', ']');
			if (raw.Length == 0 || raw.Contains("://", StringComparison.Ordinal))
				continue;
			string full;
			if (raw.StartsWith("~/", StringComparison.Ordinal))
				full = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw[2..]);
			else if (Path.IsPathRooted(raw))
				full = raw;
			else
				full = Path.Combine(folder, raw);
			yield return Path.GetFullPath(full);
		}
	}

	[GeneratedRegex(@"(?:^|(?<=\s))@((?:[^\s\\]|\\ )+)", RegexOptions.Multiline)]
	private static partial Regex ImportToken();

	[GeneratedRegex(@"^(```|~~~)[^\n]*\n.*?^\1[^\n]*$", RegexOptions.Multiline | RegexOptions.Singleline)]
	private static partial Regex FencedBlock();

	[GeneratedRegex(@"`[^`\n]*`")]
	private static partial Regex CodeSpan();

	[GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
	private static partial Regex HtmlComment();
}

/// <summary>
/// Files that appear during a session: a BEANCODE.md (and its .beancode files and BEANCODE.local.md) in a folder below the workspace, read the first
/// time the model reads or changes a file there, and a rule whose <c>paths:</c> list matches the touched file. Like Claude Code's nested memory, they
/// are attached to the result of the tool call that touched the file, once per session.
/// </summary>
internal sealed class NestedInstructions(InstructionLoader loader, IReadOnlyList<InstructionFile> startup, IEnumerable<InstructionFile> conditionalRules)
{
	readonly object _gate = new();
	readonly HashSet<string> _shown = [.. startup.Select(f => Path.GetFullPath(f.Path))];
	readonly HashSet<string> _visitedFolders = new(StringComparer.Ordinal);
	readonly List<InstructionFile> _startupRules = [.. conditionalRules];
	readonly List<InstructionFile> _rules = [.. conditionalRules];

	/// <summary>A tracker for a helper agent: it starts from the files of the session's start and finds the files below the workspace on its own.</summary>
	public NestedInstructions ForHelper() => new(loader, startup, _startupRules);

	/// <summary>The new instruction text for a file a tool read or changed, or null when there is nothing new.</summary>
	public string? OnFileTouched(string file)
	{
		if (!loader.Settings.ProjectFiles || string.IsNullOrWhiteSpace(file))
			return null;
		var full = Path.GetFullPath(file);
		if (!loader.IsInsideWorkspace(full))
			return null;
		var found = new List<InstructionFile>();
		lock (_gate)
		{
			var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(loader.Settings.Workspace));
			var folders = new List<string>();
			for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > workspace.Length && loader.IsInsideWorkspace(dir); dir = Path.GetDirectoryName(dir))
				folders.Add(dir);
			folders.Reverse();
			var seen = new HashSet<string>(_shown, StringComparer.Ordinal);
			var blocked = new List<string>();
			foreach (var folder in folders)
			{
				if (!_visitedFolders.Add(folder))
					continue;
				var conditional = new List<InstructionFile>();
				loader.AddFolder(folder, found, conditional, seen, blocked);
				_rules.AddRange(conditional);
			}
			foreach (var rule in _rules.ToList())
			{
				if (_shown.Contains(Path.GetFullPath(rule.Path)) || found.Contains(rule))
					continue;
				var baseFolder = RuleBase(rule.Path);
				var relative = Path.GetRelativePath(baseFolder, full).Replace('\\', '/');
				if (rule.Paths!.Any(p => GlobMatcher.IsMatch(p, relative) || GlobMatcher.IsMatch(p, full)))
					found.Add(rule);
			}
			foreach (var f in found)
				_shown.Add(Path.GetFullPath(f.Path));
		}
		return found.Count == 0 ? null : InstructionText.RenderAttachment(found);
	}

	/// <summary>The folder a rule's paths are relative to: the folder that holds its <c>.beancode</c> folder.</summary>
	static string RuleBase(string rulePath)
	{
		var marker = Path.DirectorySeparatorChar + InstructionLoader.ConfigFolder + Path.DirectorySeparatorChar;
		var at = rulePath.LastIndexOf(marker, StringComparison.Ordinal);
		return at > 0 ? rulePath[..at] : Path.GetDirectoryName(rulePath)!;
	}

	/// <summary>Forget what was attached (a new conversation or a compaction): the next touch attaches the files again.</summary>
	public void Reset()
	{
		lock (_gate)
		{
			_shown.Clear();
			_shown.UnionWith(startup.Select(f => Path.GetFullPath(f.Path)));
			_visitedFolders.Clear();
			_rules.Clear();
			_rules.AddRange(_startupRules);
		}
	}
}

/// <summary>How instruction files are written into the prompt, with Claude Code's wording, and the size warnings.</summary>
internal static class InstructionText
{
	public const string Header =
		"Codebase and user instructions are shown below. Be sure to adhere to these instructions. IMPORTANT: These instructions OVERRIDE any default behavior and you MUST follow them exactly as written.";

	/// <summary>A file's size above which a warning is shown, at least this many characters (Claude Code's number).</summary>
	public const int MinFileLimitChars = 40_000;

	/// <summary>The total size above which a warning is shown, at least this many characters (Claude Code's number).</summary>
	public const int MinTotalLimitChars = 120_000;

	public static string Describe(InstructionKind kind) => kind switch
	{
		InstructionKind.User => "user's private global instructions for all projects",
		InstructionKind.Local => "user's private project instructions, not checked in",
		_ => "project instructions, checked into the codebase",
	};

	static string Block(InstructionFile f) => $"Contents of {f.Path} ({Describe(f.Kind)}):\n\n{f.Content}";

	/// <summary>The block for the system prompt; null when there are no files.</summary>
	public static string? Render(IEnumerable<InstructionFile> files)
	{
		var list = files.ToList();
		return list.Count == 0 ? null : Header + "\n\n" + string.Join("\n\n", list.Select(Block));
	}

	/// <summary>The text attached to a tool result for files found during the session.</summary>
	public static string RenderAttachment(IEnumerable<InstructionFile> files) =>
		"<instructions>\nInstruction files for the folder of this file. Follow them while you work there.\n\n" + string.Join("\n\n", files.Select(Block)) + "\n</instructions>";

	/// <summary>The per-file limit: 5% of the model's window in characters, at least <see cref="MinFileLimitChars"/>.</summary>
	public static int FileLimit(int contextTokens) => Math.Max(MinFileLimitChars, (int)Math.Round(contextTokens * 0.05 * ContextMeter.CharsPerToken));

	/// <summary>The total limit: the per-file limit or <see cref="MinTotalLimitChars"/>, whichever is larger.</summary>
	public static int TotalLimit(int contextTokens) => Math.Max(MinTotalLimitChars, FileLimit(contextTokens));

	/// <summary>Claude Code's two warnings: one per file above the file limit, and one when the files together are above the total limit.</summary>
	public static IReadOnlyList<string> Warnings(IEnumerable<InstructionFile> files, int contextTokens)
	{
		var list = files.ToList();
		var fileLimit = FileLimit(contextTokens);
		var totalLimit = TotalLimit(contextTokens);
		var warnings = new List<string>();
		foreach (var f in list.Where(f => f.Content.Length > fileLimit))
			warnings.Add(string.Create(CultureInfo.InvariantCulture, $"Large {f.Path} will impact performance ({f.Content.Length:N0} chars > {fileLimit:N0})"));
		var counted = list.Where(f => f.Content.Length <= fileLimit).ToList();
		var total = counted.Sum(f => f.Content.Length);
		if (total > totalLimit)
		{
			var largest = string.Join(", ", counted.OrderByDescending(f => f.Content.Length).Take(3).Select(f => string.Create(CultureInfo.InvariantCulture, $"{f.Path} ({f.Content.Length:N0})")));
			warnings.Add(string.Create(CultureInfo.InvariantCulture, $"Instruction files will impact performance: {counted.Count} files, {total:N0} chars in total > {totalLimit:N0}. Largest: {largest}"));
		}
		return warnings;
	}
}
