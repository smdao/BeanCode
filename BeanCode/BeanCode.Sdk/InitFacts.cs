using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeanCode.Sdk;

/// <summary>
/// What <c>/init-compact</c> tells the model about a repository (REQ-001, INITC-2). BeanCode's own code reads a few well-known files and keeps
/// the lines that matter (the README's start, the commands of the build files, CI steps, other AI tools' instructions, the top-level layout);
/// the model reads nothing itself. Each part has a limit and the whole is cut to <see cref="MaxChars"/>, the least important parts first.
/// </summary>
internal static partial class InitFacts
{
	public const int MaxChars = 2_500;

	// Folders that say nothing about the project.
	static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { "node_modules", "bin", "obj", "build", "dist", "out", "target", "venv", ".venv", "__pycache__" };

	/// <summary>The facts as text, most important first, at most <paramref name="maxChars"/> characters.</summary>
	public static string Gather(string workspace, int maxChars = MaxChars)
	{
		// In order of importance: what is left out when the text is too long is taken from the end.
		var parts = new List<string?>
		{
			Layout(workspace),
			Makefile(workspace),
			PackageJson(workspace),
			Pyproject(workspace),
			DotNet(workspace),
			Simple(workspace, "Cargo.toml", "Rust (Cargo.toml): cargo build, cargo test, cargo test <name>"),
			Simple(workspace, "go.mod", "Go (go.mod): go build ./..., go test ./..., go test -run <Name> ./..."),
			Simple(workspace, "pom.xml", "Java (pom.xml): mvn package, mvn test, mvn -Dtest=<Class> test"),
			Gradle(workspace),
			Readme(workspace),
			AiRules(workspace),
			CiSteps(workspace),
		};
		var text = new StringBuilder();
		foreach (var part in parts.Where(p => !string.IsNullOrWhiteSpace(p)))
		{
			var block = part!.TrimEnd() + "\n";
			if (text.Length + block.Length > maxChars)
			{
				var room = maxChars - text.Length;
				if (room > 200)
					text.Append(block[..room].TrimEnd()).Append("…\n");
				break;
			}
			text.Append(block);
		}
		return text.Length == 0 ? "(no README or build file was found)" : text.ToString().TrimEnd();
	}

	static string? Read(string workspace, string name, int maxChars = 8_000)
	{
		try
		{
			var path = Path.Combine(workspace, name);
			if (!File.Exists(path) || new FileInfo(path).Length > 512 * 1024)
				return null;
			var text = File.ReadAllText(path).Replace("\r\n", "\n");
			return text.Length > maxChars ? text[..maxChars] : text;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	static string Layout(string workspace)
	{
		try
		{
			var folders = Directory.EnumerateDirectories(workspace).Select(Path.GetFileName)
				.Where(n => n is { Length: > 0 } && n[0] != '.' && !SkippedFolders.Contains(n)).Order(StringComparer.OrdinalIgnoreCase).Take(20).Select(n => n + "/");
			var files = Directory.EnumerateFiles(workspace).Select(Path.GetFileName)
				.Where(n => n is { Length: > 0 } && n[0] != '.').Order(StringComparer.OrdinalIgnoreCase).Take(25);
			return "Files at the top: " + string.Join(", ", folders.Concat(files!));
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return "";
		}
	}

	static string? Readme(string workspace)
	{
		var name = Directory.Exists(workspace)
			? Directory.EnumerateFiles(workspace, "README*").Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault()
			: null;
		if (name is null || Read(workspace, name) is not { } text)
			return null;
		var lines = text.Split('\n').Take(40).Where(l => l.Trim().Length > 0).Select(l => "  " + l.TrimEnd());
		return Cap($"README ({name}, first lines):\n" + string.Join('\n', lines), 900);
	}

	/// <summary>Each target of the Makefile with its first command.</summary>
	static string? Makefile(string workspace)
	{
		if ((Read(workspace, "Makefile") ?? Read(workspace, "makefile")) is not { } text)
			return null;
		var targets = new List<string>();
		var lines = text.Split('\n');
		for (var i = 0; i < lines.Length; i++)
		{
			var m = MakeTarget().Match(lines[i]);
			if (!m.Success || m.Groups[1].Value.StartsWith('.'))
				continue;
			var command = i + 1 < lines.Length && lines[i + 1].StartsWith('\t') ? lines[i + 1].Trim() : "";
			targets.Add($"  {m.Groups[1].Value}: {command}".TrimEnd());
		}
		return targets.Count == 0 ? null : Cap("Makefile targets:\n" + string.Join('\n', targets.Take(15)), 600);
	}

	static string? PackageJson(string workspace)
	{
		if (Read(workspace, "package.json") is not { } text)
			return null;
		try
		{
			using var doc = JsonDocument.Parse(text);
			var root = doc.RootElement;
			var lines = new List<string>();
			if (root.TryGetProperty("packageManager", out var pm) && pm.ValueKind == JsonValueKind.String)
				lines.Add("  package manager: " + pm.GetString());
			else if (File.Exists(Path.Combine(workspace, "pnpm-lock.yaml")))
				lines.Add("  package manager: pnpm");
			else if (File.Exists(Path.Combine(workspace, "yarn.lock")))
				lines.Add("  package manager: yarn");
			if (root.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object)
				lines.AddRange(scripts.EnumerateObject().Take(15).Select(s => $"  script {s.Name}: {s.Value}"));
			return lines.Count == 0 ? null : Cap("package.json:\n" + string.Join('\n', lines), 700);
		}
		catch (JsonException)
		{
			return null;
		}
	}

	/// <summary>The project's scripts, its dev dependencies and the tools configured in pyproject.toml.</summary>
	static string? Pyproject(string workspace)
	{
		if (Read(workspace, "pyproject.toml") is not { } text)
			return null;
		var lines = new List<string>();
		string? section = null;
		foreach (var raw in text.Split('\n'))
		{
			var line = raw.Trim();
			if (line.StartsWith('[') && line.EndsWith(']'))
			{
				section = line.Trim('[', ']');
				if (section.StartsWith("tool.", StringComparison.Ordinal))
					lines.Add($"  tool: {section[5..]}");
				continue;
			}
			if (line.Length == 0 || line.StartsWith('#'))
				continue;
			if (line.StartsWith("requires-python", StringComparison.Ordinal)
				|| section is "project.scripts" or "project.optional-dependencies" or "tool.pytest.ini_options" or "tool.ruff" or "tool.black" or "tool.mypy"
				|| (section?.StartsWith("tool.poetry", StringComparison.Ordinal) == true && line.Contains('=') && !line.StartsWith("version", StringComparison.Ordinal)))
				lines.Add("  " + line);
		}
		return lines.Count == 0 ? null : Cap("pyproject.toml:\n" + string.Join('\n', lines.Distinct().Take(20)), 700);
	}

	static string? DotNet(string workspace)
	{
		try
		{
			var solutions = Directory.EnumerateFiles(workspace, "*.sln*").Select(Path.GetFileName).ToList();
			var projects = Directory.EnumerateFiles(workspace, "*.csproj", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3 })
				.Select(p => Path.GetRelativePath(workspace, p).Replace('\\', '/')).Where(p => !p.Split('/').Any(SkippedFolders.Contains)).Take(10).ToList();
			if (solutions.Count == 0 && projects.Count == 0)
				return null;
			var tests = projects.Where(p => p.Contains("Test", StringComparison.OrdinalIgnoreCase)).ToList();
			return Cap(".NET: " + string.Join(", ", solutions.Concat(projects))
				+ "\n  commands: dotnet build, dotnet test" + (tests.Count > 0 ? $", one test: dotnet test {tests[0]} --filter \"FullyQualifiedName~<Name>\"" : ""), 600);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	static string? Gradle(string workspace) =>
		File.Exists(Path.Combine(workspace, "build.gradle")) || File.Exists(Path.Combine(workspace, "build.gradle.kts"))
			? "Gradle (build.gradle): ./gradlew build, ./gradlew test, ./gradlew test --tests <Class>" : null;

	static string? Simple(string workspace, string file, string text) => File.Exists(Path.Combine(workspace, file)) ? text : null;

	/// <summary>The start of other AI tools' instruction files: they often hold the conventions BEANCODE.md needs.</summary>
	static string? AiRules(string workspace)
	{
		var parts = new List<string>();
		foreach (var name in new[] { "CLAUDE.md", "AGENTS.md", ".cursorrules", ".github/copilot-instructions.md" })
			if (Read(workspace, name, 2_000) is { } text && text.Trim().Length > 0)
				parts.Add($"{name}:\n" + string.Join('\n', text.Trim().Split('\n').Take(15).Select(l => "  " + l.TrimEnd())));
		return parts.Count == 0 ? null : Cap(string.Join('\n', parts), 800);
	}

	/// <summary>The <c>run:</c> steps of the GitHub workflows: the commands the project really runs.</summary>
	static string? CiSteps(string workspace)
	{
		var folder = Path.Combine(workspace, ".github", "workflows");
		if (!Directory.Exists(folder))
			return null;
		var steps = new List<string>();
		foreach (var file in Directory.EnumerateFiles(folder, "*.y*ml").Order(StringComparer.Ordinal).Take(5))
			if (Read(workspace, Path.GetRelativePath(workspace, file)) is { } text)
				steps.AddRange(text.Split('\n').Select(l => CiRun().Match(l)).Where(m => m.Success).Select(m => "  " + m.Groups[1].Value.Trim()));
		return steps.Count == 0 ? null : Cap("CI steps (.github/workflows):\n" + string.Join('\n', steps.Distinct().Take(12)), 500);
	}

	static string Cap(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + "…";

	[GeneratedRegex(@"^([A-Za-z0-9_.\-/]+)\s*:(?!=)")]
	private static partial Regex MakeTarget();

	[GeneratedRegex(@"^\s*-?\s*run:\s*(\S.*)$")]
	private static partial Regex CiRun();
}
