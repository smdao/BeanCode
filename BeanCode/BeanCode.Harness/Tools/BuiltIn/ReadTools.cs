using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>File tools beyond plain text: regex search, notebooks, images (OCR), PDF page ranges, merge and split.</summary>
internal static partial class ReadTools
{
	const int MaxGrepMatches = 100;
	public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".heic", ".gif", ".bmp", ".tiff", ".webp"];

	// ---- grep ----

	public static AIFunction CreateGrep(Workspace workspace) => new ToolFunction(
		"Grep",
		"Search file contents with a regular expression. Optionally limit to files matching a glob (for example *.md or **/*.json) and show context lines.",
		"""
		{"type":"object","properties":{
		 "pattern":{"type":"string","description":"Regular expression to find"},
		 "glob":{"type":"string","description":"Only search files matching this glob, for example *.md"},
		 "ignore_case":{"type":"boolean","description":"Default true"},
		 "context":{"type":"integer","description":"Lines of context around each match, 0 to 3. Default 0"}},
		 "required":["pattern"]}
		""",
		async (args, ct) =>
		{
			var pattern = args.Required("pattern");
			var ignoreCase = args.Bool("ignore_case", true);
			var context = args.Int("context", 0, 0, 3);
			Regex regex;
			try
			{
				regex = new Regex(pattern, ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None, TimeSpan.FromSeconds(2));
			}
			catch (ArgumentException ex)
			{
				return $"Error: invalid regular expression ({ex.Message})";
			}

			Regex? glob = args.String("glob") is { Length: > 0 } g ? FileTools.GlobToRegexPublic(g.Trim().Replace('\\', '/')) : null;
			var files = workspace.EnumerateAllFiles()
				.Where(f => glob is null || glob.IsMatch(workspace.Relative(f)) || glob.IsMatch(Path.GetFileName(f)))
				.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
				.ToList();

			var output = new List<string>();
			var total = 0;
			var filesWithMatches = 0;
			foreach (var file in files)
			{
				ct.ThrowIfCancellationRequested();
				if (await FileTools.IsBinaryPublicAsync(file, ct))
					continue;
				var lines = await File.ReadAllLinesAsync(file, Encoding.UTF8, ct);
				var found = false;
				for (var i = 0; i < lines.Length; i++)
				{
					bool hit;
					try
					{
						hit = regex.IsMatch(lines[i]);
					}
					catch (RegexMatchTimeoutException)
					{
						return "Error: the regular expression took too long; simplify it.";
					}
					if (!hit)
						continue;
					found = true;
					total++;
					if (output.Count >= MaxGrepMatches)
						continue;
					for (var j = Math.Max(0, i - context); j <= Math.Min(lines.Length - 1, i + context); j++)
					{
						var text = lines[j].Trim();
						output.Add($"{workspace.Relative(file)}{(j == i ? ":" : "-")}{j + 1}{(j == i ? ":" : "-")} {(text.Length > 160 ? text[..160] + "…" : text)}");
					}
					if (context > 0)
						output.Add("--");
				}
				if (found)
					filesWithMatches++;
			}

			if (total == 0)
				return $"No matches for /{pattern}/ in {files.Count} file(s).";
			var result = new StringBuilder($"{total} match(es) in {filesWithMatches} file(s) for /{pattern}/:\n");
			result.AppendJoin('\n', output);
			if (total > MaxGrepMatches)
				result.Append($"\n…and {total - MaxGrepMatches} more matches. Narrow the pattern or the glob.");
			return result.ToString();
		});

	// ---- notebook ----

	public static string RenderNotebook(string json)
	{
		var root = JsonNode.Parse(json) as JsonObject ?? throw new ToolArgumentException("not a valid notebook");
		var cells = root["cells"] as JsonArray ?? [];
		var text = new StringBuilder($"Notebook with {cells.Count} cell(s):\n");
		var index = 0;
		foreach (var cell in cells)
		{
			var type = (string?)cell?["cell_type"] ?? "code";
			text.Append($"\n[{index}] {type}\n{SourceOf(cell)}\n");
			index++;
		}
		return text.ToString();
	}

	static string SourceOf(JsonNode? cell) => cell?["source"] switch
	{
		JsonArray array => string.Concat(array.Select(n => (string?)n)),
		JsonValue value => (string?)value ?? "",
		_ => "",
	};

	// ---- PDF page ranges ----

	/// <summary>Parses "3", "2-5" or "1,4,7-9" into zero-based page indexes within <paramref name="pageCount"/>.</summary>
	public static List<int> ParsePages(string? spec, int pageCount)
	{
		if (string.IsNullOrWhiteSpace(spec))
			return [.. Enumerable.Range(0, pageCount)];
		var pages = new SortedSet<int>();
		foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			var bounds = part.Split('-', StringSplitOptions.TrimEntries);
			if (bounds.Length is < 1 or > 2 || !int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from)
				|| !int.TryParse(bounds[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var to) || from < 1 || to < from)
				throw new ToolArgumentException($"invalid pages \"{spec}\"; use for example 3, 2-5 or 1,4,7-9");
			for (var p = from; p <= Math.Min(to, pageCount); p++)
				pages.Add(p - 1);
		}
		if (pages.Count == 0)
			throw new ToolArgumentException($"the PDF has {pageCount} page(s); \"{spec}\" is outside it");
		return [.. pages];
	}

	public static AIFunction CreateImportFile(AgentRun run, Workspace workspace, IDeviceActions device) => new ToolFunction(
		"import_file",
		"Ask the user to pick a file from their device (Files app, iCloud Drive, a folder) and copy it into the workspace so it can be read. Use it when the user mentions a file that is not in the workspace.",
		"""{"type":"object","properties":{}}""",
		async (_, ct) =>
		{
			run.ReportProgress("Waiting for you to pick a file", waitingForUser: true);
			var picked = await device.PickFileAsync(ct);
			if (picked is null)
				return $"{InstrumentedTool.DeclinedPrefix} to pick a file.";
			var imports = Path.Combine(workspace.Root, "imports");
			Directory.CreateDirectory(imports);
			var target = Path.Combine(imports, Path.GetFileName(picked));
			for (var n = 2; File.Exists(target); n++)
				target = Path.Combine(imports, $"{Path.GetFileNameWithoutExtension(picked)}-{n}{Path.GetExtension(picked)}");
			File.Copy(picked, target);
			var size = new FileInfo(target).Length;
			return $"Imported {workspace.Relative(target)} ({size:N0} bytes). Read it with Read.";
		});
}
