using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

internal static partial class FileTools
{
	const int DetailedListMax = 20;
	/// <summary>How many files Glob looks at before it stops: names are cheap to list, but a folder with millions of files must not take minutes.</summary>
	const int GlobScanLimit = 100_000;
	/// <summary>The size of a Glob answer when the host does not say how much a tool result may hold, and the least it is cut to.</summary>
	const int GlobDefaultChars = 4_000, GlobMinChars = 600;
	/// <summary>Room kept at the end of a Glob answer for the line that says what was left out.</summary>
	const int GlobTrailerChars = 200;
	const int MaxSearchMatches = 50;
	const int PdfChunkChars = 3_000;
	const long MaxPdfBytes = 20 * 1024 * 1024;
	const int MaxWriteChars = 1_000_000;
	const string TempPrefix = ".tmp-";
	// Write takes any text file, as Claude Code's does (.jsx, .tsx, .vue, .go, Dockerfile…). Only files that text would break are refused.
	static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".tif", ".tiff", ".heic", ".pdf", ".zip", ".gz", ".tgz", ".bz2", ".xz", ".7z", ".rar", ".tar",
		".jar", ".war", ".exe", ".dll", ".so", ".dylib", ".bin", ".o", ".a", ".lib", ".class", ".pyc", ".wasm", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
		".mp3", ".mp4", ".mov", ".avi", ".wav", ".flac", ".mkv", ".ttf", ".otf", ".woff", ".woff2", ".sqlite", ".db", ".dmg", ".pkg", ".iso",
	};
	static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

	/// <summary>
	/// Glob: the files of the workspace that match a pattern, newest first. The answer is held to <paramref name="resultChars"/> (what a tool result may hold, which is small for a model with
	/// a small window): a longer list ends with a line that says how many files are not shown, so a folder with thousands of matches cannot fill the model's window.
	/// </summary>
	/// <param name="workspace">The folder the tool lists.</param>
	/// <param name="resultChars">How many characters an answer may have; null when the host does not say.</param>
	public static AIFunction CreateListFiles(Workspace workspace, Func<int?>? resultChars = null) => new ToolFunction(
		"Glob",
		"List all files in the workspace. Use before Read when you don't know the exact file name.",
		"""
		{"type":"object","properties":{
		 "pattern":{"type":"string","description":"Glob pattern such as *.md, notes/* or **/*.txt. Default *"}}}
		""",
		(args, _) =>
		{
			var pattern = args.String("pattern") is { Length: > 0 } p ? p.Trim().Replace('\\', '/') : "*";
			// A pattern without wildcards (often a word the model copied from the question) means
			// "file names containing this text" rather than an exact name.
			if (pattern.IndexOfAny(['*', '?']) < 0)
				pattern = $"**/*{pattern}*";
			var matcher = GlobToRegex(pattern);
			var matchName = !pattern.Contains('/');

			// The workspace's own listing, as Grep uses: it leaves out the folders of tools and builds (.git, node_modules, bin, obj, ...) and the files of an unfinished write.
			var scanned = workspace.EnumerateAllFiles(maxFiles: GlobScanLimit + 1).Select(f => new FileInfo(f)).ToList();
			var scanCut = scanned.Count > GlobScanLimit;
			var all = scanCut ? scanned.GetRange(0, GlobScanLimit) : scanned;
			if (all.Count == 0)
				return Task.FromResult("The workspace is empty.");

			var files = all
				.Where(f => matcher.IsMatch(matchName ? f.Name : workspace.Relative(f.FullName)))
				.OrderByDescending(f => f.LastWriteTime)
				.ToList();
			if (files.Count == 0)
				return Task.FromResult($"No files match '{pattern}'. All {all.Count} file(s) in the workspace: {string.Join(", ", all.Take(15).Select(f => workspace.Relative(f.FullName)))}.");

			// Apple's on-device model has a ~4K token window, so long lists drop sizes and dates to stay small, and the answer never goes past what a tool result may hold: what does not fit is
			// counted in the last line. Every line is the whole path, as Read takes it: a small model copies what it sees, and a bare name under a folder heading came back as a file that "was not found".
			var limit = Math.Max(GlobMinChars, resultChars?.Invoke() ?? GlobDefaultChars) - GlobTrailerChars;
			var shown = 0;
			var text = new StringBuilder($"{files.Count} file(s) in workspace");
			if (files.Count <= DetailedListMax)
			{
				text.Append(":\n");
				foreach (var f in files)
				{
					var line = $"{workspace.Relative(f.FullName)} · {FormatSize(f.Length)} · {f.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}\n";
					if (shown > 0 && text.Length + line.Length > limit)
						break;

					text.Append(line);
					shown++;
				}
			}
			else
			{
				text.Append(", newest first, paths only (use a narrower pattern to see sizes and dates):\n");
				foreach (var f in files)
				{
					var line = workspace.Relative(f.FullName) + "\n";
					if (shown > 0 && text.Length + line.Length > limit)
						break;

					text.Append(line);
					shown++;
				}
			}

			if (shown < files.Count)
				text.Append($"…and {files.Count - shown} more file(s) not shown; use a narrower pattern.");
			if (scanCut)
				text.Append($" The workspace holds more than {GlobScanLimit:N0} files; only the first {GlobScanLimit:N0} were searched.");
			return Task.FromResult(text.ToString().TrimEnd());
		});

	/// <summary>
	/// The answer of a tool that was given a file that is not there. A small model often asks for a file by its name alone and leaves out the folder, and "use Glob" sends it back to the same list,
	/// so when files of that name exist in the workspace the answer gives their paths.
	/// </summary>
	/// <param name="workspace">The folder searched for a file of that name.</param>
	/// <param name="requested">The path the model asked for, as it wrote it.</param>
	internal static string FileNotFound(Workspace workspace, string requested)
	{
		const string Plain = "Error: file not found. Use Glob to see available files.";
		const int MaxSuggested = 5;
		var name = Path.GetFileName(requested.Trim().Replace('\\', '/'));
		if (name.Length == 0)
			return Plain;

		List<string> paths;
		try
		{
			paths = workspace.EnumerateAllFiles(maxFiles: GlobScanLimit)
				.Where(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase))
				.Take(MaxSuggested + 1)
				.Select(workspace.Relative)
				.ToList();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return Plain;
		}

		return paths.Count switch
		{
			0 => Plain,
			1 => $"Error: file not found. A file with that name is at {paths[0]}; use that path.",
			_ => $"Error: file not found. Files with that name: {string.Join(", ", paths.Take(MaxSuggested))}{(paths.Count > MaxSuggested ? ", …" : "")}; use the right path.",
		};
	}

	public static AIFunction CreateReadFile(Workspace workspace, IDeviceActions device) => new ToolFunction(
		"Read",
		"Read a file: text, PDF (use pages), Jupyter notebook, or an image (its text is read with OCR). Large files are returned in chunks; use offset to read further.",
		"""
		{"type":"object","properties":{
		 "file_path":{"type":"string","description":"File path relative to the workspace"},
		 "offset":{"type":"integer","description":"Character position to start reading from. Default 0"},
		 "limit":{"type":"integer","description":"Maximum characters to read, 1 to 4000. Default 3000"},
		 "pages":{"type":"string","description":"For PDFs: pages to read, for example 2-5"}},
		 "required":["file_path"]}
		""",
		async (args, ct) =>
		{
			var full = workspace.ResolveForRead(args.Required("file_path"));
			var relative = workspace.Relative(full);
			if (!File.Exists(full))
				return FileNotFound(workspace, args.Required("file_path"));
			var extension = Path.GetExtension(full).ToLowerInvariant();
			if (extension == ".pdf")
				return await ReadPdfTextAsync(full, relative, args.String("pages"), args.Int("offset", 0, 0, int.MaxValue), "Read", device, null, ct);
			if (ReadTools.ImageExtensions.Contains(extension))
				return await ReadImageAsync(full, relative, device, ct);

			string content;
			if (extension == ".ipynb")
			{
				content = ReadTools.RenderNotebook(await File.ReadAllTextAsync(full, Encoding.UTF8, ct));
			}
			else
			{
				if (await IsBinaryAsync(full, ct))
					return "Error: binary file";
				content = await File.ReadAllTextAsync(full, Encoding.UTF8, ct);
			}
			var offset = args.Int("offset", 0, 0, int.MaxValue);
			var limit = args.Int("limit", 3000, 1, 4000);
			if (content.Length == 0)
				return $"File: {relative} is empty.";
			if (offset >= content.Length)
				return $"Error: offset {offset} is past the end of the file ({content.Length} chars)";

			var end = Math.Min(content.Length, offset + limit);
			var text = new StringBuilder($"File: {relative} (chars {offset}–{end} of {content.Length})\n");
			text.Append(content, offset, end - offset);
			if (end < content.Length)
				text.Append($"\n[{content.Length - end} more chars — call Read with offset={end}]");
			return text.ToString();
		});

	static async Task<string> ReadImageAsync(string full, string relative, IDeviceActions device, CancellationToken ct)
	{
		var text = (await device.RecognizeTextAsync(full, ct)).Trim();
		if (text.Length == 0)
			return $"Image: {relative}. No text was found in it. This app has no vision model, so only text inside images can be read (OCR).";
		return $"Image: {relative} (text found by OCR, {text.Length} chars; the picture itself cannot be viewed)\n{(text.Length > 3000 ? text[..3000] + "…" : text)}";
	}

	const int MaxOcrPages = 5;

	/// <summary>Text of a PDF (optionally only some pages), falling back to OCR for scanned pages.</summary>
	internal static async Task<string> ReadPdfTextAsync(string full, string label, string? pagesSpec, int offset, string toolName, IDeviceActions device, Action<string>? progress, CancellationToken ct)
	{
		if (!await HasPdfHeaderAsync(full, ct))
			return "Error: this is not a PDF file.";

		progress?.Invoke("Extracting text");
		var pages = device.ExtractPdfPages(full);
		var indexes = ReadTools.ParsePages(pagesSpec, pages.Count);
		var scanned = !indexes.Any(i => pages[i].Any(char.IsLetter));

		var parts = new List<(int Page, string Text)>();
		var note = "";
		if (scanned)
		{
			var ocr = indexes.Take(MaxOcrPages).ToList();
			progress?.Invoke($"No text layer; reading {ocr.Count} page(s) with OCR");
			foreach (var i in ocr)
				parts.Add((i, await device.RecognizePdfPageAsync(full, i, ct)));
			if (indexes.Count > ocr.Count)
				note = $"\n[OCR read only the first {MaxOcrPages} of the {indexes.Count} selected pages; call again with pages=\"{indexes[MaxOcrPages] + 1}-{indexes[^1] + 1}\"]";
		}
		else
		{
			parts.AddRange(indexes.Select(i => (i, pages[i])));
		}

		var text = string.Join("\n", parts.Select(p => $"--- page {p.Page + 1} ---\n{p.Text.Trim()}"));
		if (!parts.Any(p => p.Text.Any(char.IsLetter)))
			return $"The PDF has {pages.Count} page(s) but no readable text, even with OCR.";

		if (offset >= text.Length)
			return $"Error: offset {offset} is past the end of the text ({text.Length} chars)";
		var end = Math.Min(text.Length, offset + PdfChunkChars);
		var scope = string.IsNullOrWhiteSpace(pagesSpec) ? "" : $", pages {pagesSpec}";
		var result = new StringBuilder($"PDF: {label} ({pages.Count} pages{scope}{(scanned ? ", read with OCR" : "")}, chars {offset}–{end} of {text.Length})\n");
		result.Append(text, offset, end - offset);
		if (end < text.Length)
			result.Append($"\n[{text.Length - end} more chars — call {toolName} with offset={end}{(string.IsNullOrWhiteSpace(pagesSpec) ? "" : $" and the same pages")}]");
		return result.ToString() + note;
	}


	public static AIFunction CreateWriteFile(AgentRun run, Workspace workspace, Func<bool> acceptsOverwrite) => new ToolFunction(
		"Write",
		"Create or update a text file in the workspace, only when the user asks to save something. Put the complete text in one call. mode='overwrite' replaces the file, mode='append' adds to the end.",
		"""
		{"type":"object","properties":{
		 "file_path":{"type":"string","description":"File path relative to the workspace, for example notes.md"},
		 "content":{"type":"string","description":"Text to write"},
		 "mode":{"type":"string","enum":["overwrite","append"],"description":"Default overwrite"}},
		 "required":["file_path","content"]}
		""",
		async (args, ct) =>
		{
			if (!run.AllowFileWrites && run.UserRequest is { } request && !ToolRouter.AsksForFile(request))
				return "Error: the user did not ask to save a file. Nothing was written. Answer in the chat instead.";
			var path = args.Required("file_path").Trim();
			var content = args.String("content") ?? throw new ToolArgumentException("'content' is required");
			var mode = (args.String("mode") ?? "overwrite").Trim().ToLowerInvariant();
			if (mode is not ("overwrite" or "append"))
				return "Error: 'mode' must be 'overwrite' or 'append'";
			if (content.Length > MaxWriteChars)
				return "Error: content is larger than 1 MB";

			if (string.IsNullOrWhiteSpace(content))
				return "Error: content is empty. Nothing was written. Put the text to save in 'content'.";
			if (Path.GetFileName(path.TrimEnd('/', '\\')).Length == 0 || path.EndsWith('/') || path.EndsWith('\\'))
				return "Error: the path names a folder, not a file, for example notes.md";

			var extension = Path.GetExtension(path).ToLowerInvariant();
			if (BinaryExtensions.Contains(extension))
				return $"Error: {extension} is a binary file type; Write saves text only. Write the file's source instead (for example an .svg instead of a .png).";

			var full = workspace.Resolve(path);
			var relative = workspace.Relative(full);
			var exists = File.Exists(full);

			// The text goes with the question, so the host can show the user what they are approving.
			var input = new System.Text.Json.Nodes.JsonObject { ["file_path"] = relative, ["content"] = content, ["mode"] = mode };
			// A running skill's allowed-tools (Write, Write(./docs/**)) cover changing an existing file too, as in Claude Code.
			if (exists && !acceptsOverwrite() && !run.SkillGrants.Allows(ToolNames.Write, new System.Text.Json.Nodes.JsonObject { ["file_path"] = full }, workspace.Root))
			{
				var append = mode == "append";
				run.ReportProgress($"Waiting for your approval to {(append ? "append to" : "overwrite")} {relative}", waitingForUser: true);
				var answer = await run.RequestPermissionAsync(ToolNames.Write, input, append ? "Append to file?" : "Overwrite file?",
					append ? $"The assistant wants to add to the end of {relative}." : $"The assistant wants to replace {relative}.", "The file already exists.", ct);
				var stop = answer is PermissionResultDeny { Interrupt: true };
				if (stop)
					run.StopAfterCall();
				// A host that is still asking the user says so in its own words (PermissionResultDeny.Verbatim): not the user's no, and no other way to suggest.
				if (answer is PermissionResultDeny { Verbatim: true } waiting && !string.IsNullOrWhiteSpace(waiting.Message))
					return "Error: " + waiting.Message;
				// "No, and stop": the model reads the host's words, as for a refused approval, and is not offered another way to write.
				if (stop && answer is PermissionResultDeny { Message: var why })
					return $"User declined to {(append ? "append to" : "overwrite")} {relative}. {(string.IsNullOrWhiteSpace(why) ? "Ask the user what to do instead." : why)}";
				if (answer is not PermissionResultAllow)
					return append
						? $"User declined to append to {relative}. Ask the user what to do instead."
						: $"User declined to overwrite {relative}. Ask for a new name or use mode='append'.";
			}
			run.ReportProgress($"Saving {content.Length:N0} chars ({mode})");

			var directory = Path.GetDirectoryName(full)!;
			Directory.CreateDirectory(directory);
			if (mode == "append")
			{
				await File.AppendAllTextAsync(full, content, Utf8NoBom, ct);
			}
			else
			{
				// Write to a temporary file first so an interrupted write never leaves a half-written file.
				var temp = Path.Combine(directory, $"{TempPrefix}{Guid.NewGuid():N}");
				await File.WriteAllTextAsync(temp, content, Utf8NoBom, ct);
				File.Move(temp, full, overwrite: true);
			}

			var outcome = !exists ? "created" : mode == "append" ? "appended" : "overwritten";
			return $"Wrote {content.Length} chars to {relative} ({outcome}).";
		});

	public static AIFunction CreateEditFile(Workspace workspace) => new ToolFunction(
		"Edit",
		"Replace exact text in a workspace file without rewriting the whole file. Read the file first and copy old_string exactly.",
		"""
		{"type":"object","properties":{
		 "file_path":{"type":"string"},
		 "old_string":{"type":"string","description":"Exact text to replace"},
		 "new_string":{"type":"string"},
		 "replace_all":{"type":"boolean","description":"Replace every occurrence. Default false"}},
		 "required":["file_path","old_string","new_string"]}
		""",
		async (args, ct) =>
		{
			var full = workspace.Resolve(args.Required("file_path"));
			var relative = workspace.Relative(full);
			if (!File.Exists(full))
				return FileNotFound(workspace, args.Required("file_path"));
			if (await IsBinaryAsync(full, ct))
				return "Error: binary file";

			var oldText = args.String("old_string") ?? "";
			if (oldText.Length == 0)
				return "Error: 'old_string' is required";
			var newText = args.String("new_string") ?? throw new ToolArgumentException("'new_string' is required");
			var replaceAll = args.Bool("replace_all", false);

			var content = await File.ReadAllTextAsync(full, Encoding.UTF8, ct);
			var count = CountOccurrences(content, oldText);
			if (count == 0)
				return $"Error: old_string was not found in {relative}. Call Read and copy the exact text, including spaces and line breaks.";
			if (count > 1 && !replaceAll)
				return $"Error: old_string appears {count} times in {relative}. Include more surrounding text to make it unique, or set replace_all=true.";

			var index = content.IndexOf(oldText, StringComparison.Ordinal);
			var updated = replaceAll
				? content.Replace(oldText, newText, StringComparison.Ordinal)
				: string.Concat(content.AsSpan(0, index), newText, content.AsSpan(index + oldText.Length));
			await WriteAtomicallyAsync(full, updated, ct);
			var replaced = replaceAll ? count : 1;
			return $"Edited {relative}: replaced {replaced} occurrence{(replaced == 1 ? "" : "s")} ({content.Length:N0} → {updated.Length:N0} chars).";
		});

	public static AIFunction CreateSearchFiles(Workspace workspace) => new ToolFunction(
		"search_files",
		"Search the text of every workspace file. Returns matching lines as path:line: text.",
		// No file-pattern parameter: Apple's model fills optional strings with words from the
		// question, which silently narrowed the search to no files.
		"""
		{"type":"object","properties":{
		 "query":{"type":"string","description":"Text to find, case-insensitive"}},
		 "required":["query"]}
		""",
		async (args, ct) =>
		{
			var query = args.Required("query");
			var files = Directory.EnumerateFiles(workspace.Root, "*", SearchOption.AllDirectories)
				.Where(f => !Path.GetFileName(f).StartsWith(TempPrefix, StringComparison.Ordinal))
				.OrderBy(f => workspace.Relative(f), StringComparer.OrdinalIgnoreCase)
				.ToList();

			var matches = new List<string>();
			var total = 0;
			var filesWithMatches = 0;
			foreach (var file in files)
			{
				if (await IsBinaryAsync(file, ct))
					continue;
				var lineNumber = 0;
				var found = false;
				foreach (var line in await File.ReadAllLinesAsync(file, Encoding.UTF8, ct))
				{
					lineNumber++;
					if (!line.Contains(query, StringComparison.OrdinalIgnoreCase))
						continue;
					found = true;
					total++;
					if (matches.Count < MaxSearchMatches)
					{
						var text = line.Trim();
						matches.Add($"{workspace.Relative(file)}:{lineNumber}: {(text.Length > 160 ? text[..160] + "…" : text)}");
					}
				}
				if (found)
					filesWithMatches++;
			}

			if (total == 0)
				return $"No matches for \"{query}\" in {files.Count} file(s).";
			var result = new StringBuilder($"{total} match(es) in {filesWithMatches} file(s) for \"{query}\":\n");
			result.AppendJoin('\n', matches);
			if (total > matches.Count)
				result.Append($"\n…and {total - matches.Count} more. Use a more specific query.");
			return result.ToString();
		});

}
