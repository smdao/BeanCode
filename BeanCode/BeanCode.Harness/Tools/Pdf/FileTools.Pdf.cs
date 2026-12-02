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
	public static AIFunction CreateReadPdf(AgentRun run, ToolServices services) => new ToolFunction(
		"read_pdf",
		"Read the text of a PDF from the workspace (path) or the web (url), optionally only some pages. Scanned PDFs are read with OCR. Long PDFs are returned in chunks; use offset to read further.",
		"""
		{"type":"object","properties":{
		 "path":{"type":"string","description":"PDF file in the workspace"},
		 "url":{"type":"string","description":"http or https link to a PDF"},
		 "pages":{"type":"string","description":"Pages to read, for example 2-5. Default all"},
		 "offset":{"type":"integer","description":"Character position to start from. Default 0"}}}
		""",
		async (args, ct) =>
		{
			string full, label;
			var path = args.String("path");
			// The model sometimes fills both optional fields; a url that is not a link falls back to path.
			if (args.String("url") is { Length: > 0 } url
				&& (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" || string.IsNullOrWhiteSpace(path)))
			{
				if (uri is null || uri.Scheme is not ("http" or "https"))
					return "Error: only absolute http or https URLs are allowed";
				if (run.Options.BlockPrivateNetworkUrls && await PrivateNetwork.IsPrivateHostAsync(uri, ct))
					return "Error: URLs on localhost or private networks are not allowed";
				run.ReportProgress($"Downloading PDF from {uri.Host}");
				full = await DownloadPdfAsync(uri, run.Options.BlockPrivateNetworkUrls, ct);
				label = uri.ToString();
				run.AddSource(Path.GetFileName(uri.AbsolutePath) is { Length: > 0 } name ? name : uri.Host, label);
			}
			else
			{
				full = services.Workspace.Resolve(path ?? throw new ToolArgumentException("give either 'path' or 'url'"));
				label = services.Workspace.Relative(full);
				if (!File.Exists(full))
					return FileNotFound(services.Workspace, path);
			}

			return await ReadPdfTextAsync(full, label, args.String("pages"), args.Int("offset", 0, 0, int.MaxValue), "read_pdf", services.Device, m => run.ReportProgress(m), ct);
		});

	static async Task<string> DownloadPdfAsync(Uri uri, bool blockPrivate, CancellationToken ct)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeout.CancelAfter(TimeSpan.FromSeconds(30));
		using var response = await Http.GetAsync(uri, blockPrivate, timeout.Token);
		if (!response.IsSuccessStatusCode)
			throw new ToolArgumentException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {uri}");
		return await SavePdfAsync(response, timeout.Token);
	}

	/// <summary>Saves a PDF response body to the cache folder (at most 20 MB) and returns the file path.</summary>
	internal static async Task<string> SavePdfAsync(HttpResponseMessage response, CancellationToken ct)
	{
		if (response.Content.Headers.ContentLength > MaxPdfBytes)
			throw new ToolArgumentException("the PDF is larger than 20 MB");

		var path = Path.Combine(Path.GetTempPath(), $"download-{Guid.NewGuid():N}.pdf");
		await using (var source = await response.Content.ReadAsStreamAsync(ct))
		await using (var target = File.Create(path))
		{
			var buffer = new byte[81920];
			long total = 0;
			int read;
			while ((read = await source.ReadAsync(buffer, ct)) > 0)
			{
				total += read;
				if (total > MaxPdfBytes)
					throw new ToolArgumentException("the PDF is larger than 20 MB");
				await target.WriteAsync(buffer.AsMemory(0, read), ct);
			}
		}
		return path;
	}

	static async Task<bool> HasPdfHeaderAsync(string path, CancellationToken ct)
	{
		var header = new byte[5];
		await using var stream = File.OpenRead(path);
		return await stream.ReadAsync(header, ct) == 5 && Encoding.ASCII.GetString(header) == "%PDF-";
	}

	static int CountOccurrences(string text, string value)
	{
		var count = 0;
		for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
			count++;
		return count;
	}

	static async Task WriteAtomicallyAsync(string full, string content, CancellationToken ct)
	{
		var temp = Path.Combine(Path.GetDirectoryName(full)!, $"{TempPrefix}{Guid.NewGuid():N}");
		await File.WriteAllTextAsync(temp, content, Utf8NoBom, ct);
		File.Move(temp, full, overwrite: true);
	}

	internal static Regex GlobToRegexPublic(string glob) => GlobToRegex(glob);

	internal static Task<bool> IsBinaryPublicAsync(string path, CancellationToken ct) => IsBinaryAsync(path, ct);

	static Regex GlobToRegex(string glob)
	{
		var pattern = new StringBuilder("^");
		for (var i = 0; i < glob.Length; i++)
		{
			var c = glob[i];
			if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
			{
				var slash = i + 2 < glob.Length && glob[i + 2] == '/';
				pattern.Append(slash ? "(.*/)?" : ".*");
				i += slash ? 2 : 1;
			}
			else
			{
				pattern.Append(c switch
				{
					'*' => "[^/]*",
					'?' => "[^/]",
					_ => Regex.Escape(c.ToString()),
				});
			}
		}
		return new Regex(pattern.Append('$').ToString(), RegexOptions.IgnoreCase);
	}

	static async Task<bool> IsBinaryAsync(string path, CancellationToken ct)
	{
		var buffer = new byte[8192];
		await using var stream = File.OpenRead(path);
		var read = await stream.ReadAsync(buffer, ct);
		return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
	}

	static string FormatSize(long bytes) => bytes switch
	{
		< 1024 => $"{bytes} B",
		< 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
		_ => $"{bytes / 1024.0 / 1024.0:0.0} MB",
	};
}
