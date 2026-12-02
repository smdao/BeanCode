using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Skills;
using Microsoft.Extensions.AI;
using System.Text;

namespace BeanCode.Sdk;

/// <param name="Steps">Optional "steps:" line: the stages the plan card shows while the skill runs.</param>
/// <param name="AdvanceOn">Optional "advance:" line: the tool whose successful call finishes one stage.</param>
/// <param name="Tools">Optional "tools:" line: the only tools the skill's run is given (so a small model does not have to find them).</param>
/// <param name="Triggers">Optional "triggers:" line: phrases that start the skill when they appear in a chat message, without a slash.</param>
public sealed record Skill(string Name, string Description, bool BuiltIn, IReadOnlyList<string>? Steps = null, string? AdvanceOn = null,
	IReadOnlyList<string>? Tools = null, IReadOnlyList<string>? Triggers = null);

/// <summary>
/// Task instructions the model loads on demand with Skill, so they cost context only when
/// used. Built-in skills are embedded in the SDK (Skills/*.md); users (or the model, with create_skill) add
/// .md files to the workspace's skills folder, or a folder skills/name/SKILL.md that may hold more
/// files next to it. Each file starts with "name:" and "description:" lines between "---" markers,
/// followed by the instructions.
/// </summary>
public sealed class SkillLibrary(Workspace workspace)
{
	const string ResourcePrefix = "BeanCode.Harness.Skills.";

	readonly Dictionary<string, (Skill Skill, string Body)> _builtIn = new(StringComparer.OrdinalIgnoreCase);
	Task? _loading;

	public string Folder => Path.Combine(workspace.Root, "skills");

	public Task EnsureLoadedAsync() => _loading ??= LoadBuiltInAsync();

	public IReadOnlyList<Skill> List()
	{
		var skills = _builtIn.Values.Select(s => s.Skill).ToList();
		foreach (var file in UserSkillFiles())
		{
			var parsed = Parse(File.ReadAllText(file), SkillNameOf(file));
			if (skills.All(s => !s.Name.Equals(parsed.Name, StringComparison.OrdinalIgnoreCase)))
				skills.Add(parsed.ToSkill(builtIn: false));
		}
		return skills;
	}

	/// <summary>The skill one of whose <c>triggers:</c> phrases is in the message, or null. Case does not matter.</summary>
	public Skill? MatchTrigger(string text)
	{
		var lower = text.ToLowerInvariant();
		return List().FirstOrDefault(skill => skill.Triggers?.Any(t => lower.Contains(t.ToLowerInvariant())) == true);
	}

	/// <summary>The skill and its instructions, so a caller can use its metadata (steps) as well as its text.</summary>
	public (Skill Skill, string Body)? Find(string name)
	{
		foreach (var file in UserSkillFiles())
		{
			var parsed = Parse(File.ReadAllText(file), SkillNameOf(file));
			if (parsed.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
				return (parsed.ToSkill(builtIn: false), parsed.Body + ResourceNote(file));
		}
		return _builtIn.TryGetValue(name, out var skill) ? (skill.Skill, skill.Body) : null;
	}

	public string? Load(string name)
	{
		foreach (var file in UserSkillFiles())
		{
			var parsed = Parse(File.ReadAllText(file), SkillNameOf(file));
			if (parsed.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
				return parsed.Body + ResourceNote(file);
		}
		return _builtIn.TryGetValue(name, out var skill) ? skill.Body : null;
	}

	/// <summary>Writes a new skill file into the workspace's skills folder.</summary>
	public string Save(string name, string description, string instructions, bool overwrite)
	{
		var safe = ConversationNaming(name);
		if (_builtIn.ContainsKey(safe))
			throw new ToolArgumentException($"'{safe}' is a built-in skill; choose another name");
		var path = Path.Combine(Folder, safe + ".md");
		if (File.Exists(path) && !overwrite)
			throw new ToolArgumentException($"a skill named '{safe}' already exists");
		Directory.CreateDirectory(Folder);
		var steps = OneStepPerLine(instructions.Trim());
		var text = new StringBuilder("---\n")
			.Append($"name: {safe}\n")
			.Append($"description: {description.ReplaceLineEndings(" ").Trim()}\n");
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
		var tools = NameableTools.Where(t => System.Text.RegularExpressions.Regex.IsMatch(steps, $@"(?<![A-Za-z_]){t}(?![A-Za-z_])")).ToList();
		if (!tools.Contains("Write") && System.Text.RegularExpressions.Regex.IsMatch(steps, @"\b(save|write|store)\b[^.\n]*\b(file|\w+\.(md|txt|csv|json))\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
			tools.Add("Write");
		return tools;
	}

	// A small model often writes "1. a. 2. b. 3. c." on one line: a step per line reads better, for people and for the next run.
	static string OneStepPerLine(string text) =>
		text.Contains('\n') || !text.StartsWith("1.", StringComparison.Ordinal)
			? text
			: System.Text.RegularExpressions.Regex.Replace(text, @"(?<=\S)[ \t]+(?=\d{1,2}[.)]\s)", "\n");

	/// <summary>Deletes a skill the user (or the model) saved. Built-in skills cannot be deleted.</summary>
	public bool Delete(string name)
	{
		foreach (var file in UserSkillFiles())
		{
			if (!Parse(File.ReadAllText(file), SkillNameOf(file)).Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
				continue;
			if (Path.GetFileName(file).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
				Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
			else
				File.Delete(file);
			return true;
		}
		return false;
	}

	static string ConversationNaming(string name)
	{
		var cleaned = new string([.. name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-')]).Trim('-');
		if (cleaned.Length == 0)
			throw new ToolArgumentException("the skill name needs letters or digits");
		return cleaned.Length > 40 ? cleaned[..40] : cleaned;
	}

	IEnumerable<string> UserSkillFiles()
	{
		if (!Directory.Exists(Folder))
			yield break;
		foreach (var file in Directory.EnumerateFiles(Folder, "*.md"))
			yield return file;
		foreach (var directory in Directory.EnumerateDirectories(Folder))
		{
			var main = Path.Combine(directory, "SKILL.md");
			if (File.Exists(main))
				yield return main;
		}
	}

	static string SkillNameOf(string file) =>
		Path.GetFileName(file).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)
			? Path.GetFileName(Path.GetDirectoryName(file)!)
			: Path.GetFileNameWithoutExtension(file);

	string ResourceNote(string file)
	{
		if (!Path.GetFileName(file).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
			return "";
		var directory = Path.GetDirectoryName(file)!;
		var others = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
			.Where(f => !f.Equals(file, StringComparison.Ordinal))
			.Select(f => Path.GetRelativePath(workspace.Root, f).Replace('\\', '/'))
			.Take(20)
			.ToList();
		return others.Count == 0 ? "" : $"\n\nThis skill has more files; read the ones you need with Read: {string.Join(", ", others)}";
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
			var parsed = Parse(await reader.ReadToEndAsync(), fallback);
			_builtIn[parsed.Name] = (parsed.ToSkill(builtIn: true), parsed.Body);
		}
	}

	sealed record ParsedSkill(string Name, string Description, string Body, IReadOnlyList<string>? Steps, string? AdvanceOn,
		IReadOnlyList<string>? Tools, IReadOnlyList<string>? Triggers)
	{
		public Skill ToSkill(bool builtIn) => new(Name, Description, builtIn, Steps, AdvanceOn, Tools, Triggers);
	}

	static IReadOnlyList<string> List(string value) => [.. value.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

	static ParsedSkill Parse(string text, string fallbackName)
	{
		var name = fallbackName;
		var description = "";
		IReadOnlyList<string>? steps = null;
		string? advanceOn = null;
		IReadOnlyList<string>? tools = null;
		IReadOnlyList<string>? triggers = null;
		var body = text.Replace("\r", "");
		if (body.StartsWith("---\n", StringComparison.Ordinal))
		{
			var end = body.IndexOf("\n---", 4, StringComparison.Ordinal);
			if (end > 0)
			{
				foreach (var line in body[4..end].Split('\n'))
				{
					var colon = line.IndexOf(':');
					if (colon <= 0)
						continue;
					var key = line[..colon].Trim();
					var value = line[(colon + 1)..].Trim();
					if (key == "name" && value.Length > 0)
						name = value;
					else if (key == "description")
						description = value;
					else if (key == "steps" && value.Length > 0)
						steps = List(value);
					else if (key == "advance" && value.Length > 0)
						advanceOn = ToolNames.Canonical(value);
					else if (key == "tools" && value.Length > 0)
						tools = [.. List(value).Select(ToolNames.Canonical)];
					else if (key == "triggers" && value.Length > 0)
						triggers = List(value);
				}
				body = body[(end + 4)..];
			}
		}
		return new ParsedSkill(name, description, body.Trim(), steps, advanceOn, tools, triggers);
	}
}
