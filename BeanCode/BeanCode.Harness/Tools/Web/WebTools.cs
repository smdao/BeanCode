using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

internal static class WebTools
{
	const int SnippetChars = 300;
	const int MaxPageBytes = 2 * 1024 * 1024;
	const int MinReadableChars = 200;
	const int FallbackChars = 2_000;
	static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(15);
	static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(20);
	static readonly string[] TextTypes = ["text/html", "text/plain", "application/json", "text/markdown", "application/xhtml+xml"];

	public static AIFunction CreateWebSearch(AgentRun run, ISearchProvider provider) => new ToolFunction(
		"WebSearch",
		"Search the web for current information. Use short queries (1-6 words). Returns a numbered list of results with title, URL and snippet. Use WebFetch to read a result in full.",
		"""
		{"type":"object","properties":{
		 "query":{"type":"string","description":"Search keywords, 1-6 words"},
		 "max_results":{"type":"integer","description":"Number of results from 1 to 10. Default 5"},
		 "site":{"type":"string","description":"Optional domain to search within, for example vnexpress.net"}},
		 "required":["query"]}
		""",
		async (args, ct) =>
		{
			var query = args.Required("query").Trim();
			if (query.Length > 200)
				return "Error: 'query' must be at most 200 characters";
			var maxResults = args.Int("max_results", 5, 1, 10);
			var site = args.String("site")?.Trim();

			if (run.IncrementSearches() > run.Options.MaxSearches)
				return $"Search limit reached ({run.Options.MaxSearches}). Answer with the information you already have.";

			IReadOnlyList<SearchResult> results;
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
			timeout.CancelAfter(SearchTimeout);
			try
			{
				run.ReportProgress($"Waiting for {provider.Name} results");
				results = await provider.SearchAsync(query, maxResults, site, timeout.Token);
			}
			catch (OperationCanceledException) when (!ct.IsCancellationRequested)
			{
				return $"Error: search timed out after {SearchTimeout.TotalSeconds:0}s";
			}
			catch (HttpRequestException ex)
			{
				return $"Error: {provider.Name} search failed: {ex.Message}";
			}

			var unique = results
				.Where(r => Uri.TryCreate(r.Url, UriKind.Absolute, out _))
				.DistinctBy(r => r.Url.TrimEnd('/'))
				.Take(maxResults)
				.ToList();
			if (unique.Count == 0)
				return "No results. Try different or fewer keywords.";

			var text = new StringBuilder($"Results for \"{query}\" ({unique.Count}):\n");
			for (var i = 0; i < unique.Count; i++)
			{
				var r = unique[i];
				var snippet = r.Snippet.Length > SnippetChars ? r.Snippet[..SnippetChars] + "…" : r.Snippet;
				run.RememberSnippet(r.Url, $"{r.Title}: {r.Snippet}");
				text.Append($"[{i + 1}] {r.Title} — {r.Url}\n    {snippet}\n");
			}
			return text.ToString().TrimEnd();
		});

	public static AIFunction CreateFetchUrl(AgentRun run, IDeviceActions device, Func<bool>? searchIsOn = null) => new ToolFunction(
		"WebFetch",
		"Read a web page and answer a question about it. Returns only the relevant information, not the whole page. Always pass a specific question.",
		"""
		{"type":"object","properties":{
		 "url":{"type":"string","description":"Absolute http or https URL"},
		 "question":{"type":"string","description":"What to find out from the page"}},
		 "required":["url"]}
		""",
		async (args, ct) =>
		{
			var url = args.Required("url").Trim();
			var question = args.String("question") is { Length: > 0 } q ? q.Trim()
				: run.UserRequest is { Length: > 0 } request ? (request.Length > 300 ? request[..300] : request) // the model rarely passes one, and a generic summary may miss the number asked for
				: "Summarize the main points";

			if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
				return "Error: only absolute http or https URLs are allowed";
			if (!run.IsKnownUrl(url))
				return searchIsOn?.Invoke() == false
					? "Error: this link was not given by the user, and Web search is switched off, so there is no way to find a real link. Do not guess URLs. Tell the user that Web search is switched off and that they can switch it on in the Tools tab."
					: "Error: this link was not given by the user or found by a search, so it was probably guessed. Never guess URLs. If the user named a file, its content is already in the Read result; answer from that. Otherwise use WebSearch to find a real link.";
			if (run.Options.BlockPrivateNetworkUrls && await PrivateNetwork.IsPrivateHostAsync(uri, ct))
				return "Error: URLs on localhost or private networks are not allowed";

			string body;
			Uri finalUri;
			string mediaType;
			IReadOnlyList<string>? pdfPages = null;
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
			timeout.CancelAfter(FetchTimeout);
			try
			{
				run.ReportProgress($"Connecting to {uri.Host}");
				using var response = await Http.GetAsync(uri, run.Options.BlockPrivateNetworkUrls, timeout.Token);
				finalUri = response.RequestMessage?.RequestUri ?? uri;
				if (!response.IsSuccessStatusCode)
				{
					var hint = (int)response.StatusCode is 401 or 403 or 429
						? " This site blocks automated reading. Try another result, or answer from the search snippets."
						: "";
					var known = hint.Length > 0 && run.SnippetFor(url) is { Length: > 0 } snippet
						? $" What the search said about this page: {(snippet.Length > 600 ? snippet[..600] : snippet)}"
						: "";
					return $"Error: HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {url}.{hint}{known}";
				}

				mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "text/html";
				if (mediaType == "application/pdf")
				{
					// PDFs are read too, so the result does not depend on the model picking read_pdf.
					run.ReportProgress("Downloading PDF");
					var path = await FileTools.SavePdfAsync(response, timeout.Token);
					run.ReportProgress("Extracting text from the PDF");
					pdfPages = device.ExtractPdfPages(path);
					body = "";
				}
				else if (!TextTypes.Contains(mediaType))
					return $"Error: unsupported content type '{mediaType}'. Only web pages and text can be read.";

				else
				{
					run.ReportProgress($"Downloading page (HTTP {(int)response.StatusCode})");
					body = await ReadLimitedAsync(response.Content, timeout.Token);
				}
			}
			catch (OperationCanceledException) when (!ct.IsCancellationRequested)
			{
				return $"Error: timed out after {FetchTimeout.TotalSeconds:0}s";
			}
			catch (HttpRequestException ex)
			{
				return $"Error: could not load {url}: {ex.Message}";
			}

			string title, text;
			if (pdfPages is not null)
			{
				text = string.Join("\n", pdfPages.Select((page, i) => $"--- page {i + 1} ---\n{page.Trim()}"));
				if (!pdfPages.Any(p => p.Any(char.IsLetter)))
					return $"The PDF has {pdfPages.Count} page(s) but no text layer; it may contain only scanned images.";
				title = Path.GetFileName(finalUri.AbsolutePath);
			}
			else if (mediaType.Contains("html"))
			{
				run.ReportProgress($"Extracting text from {body.Length / 1024} KB of HTML");
				(title, text) = HtmlExtractor.Extract(body);
				if (text.Length < MinReadableChars)
					return "The page has almost no readable text (it may need JavaScript). Try another result.";
			}
			else
			{
				(title, text) = ("", body.Trim());
			}

			if (string.IsNullOrWhiteSpace(title))
				title = finalUri.Host;
			run.AddSource(title, finalUri.ToString());

			var header = $"Source: {finalUri}\nTitle: {title}\n";
			if (text.Length <= run.Options.FetchDirectChars)
				return $"{header}Question: {question}\nPage text:\n{text}";

			var answer = await AnswerFromChunksAsync(run, text, question, ct);
			return $"{header}Answer to \"{question}\":\n{answer}";
		});

	// A tool-less call to the same model reads the page in chunks so the main conversation
	// never holds a whole web page.
	static async Task<string> AnswerFromChunksAsync(AgentRun run, string text, string question, CancellationToken ct)
	{
		try
		{
			var notes = await ChunkReader.ExtractAsync(run.Model, run.Options, text, question, run.Options.FetchMaxChunks, "on page", message => run.ReportProgress(message), ct);
			return notes.Text ?? "The page does not contain the answer. Use the search snippets or open a different search result; do not ask the user.";
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
		{
			// If the helper model fails, fall back to the start of the page.
			return $"(Summary unavailable: {ex.GetBaseException().Message})\n{text[..Math.Min(FallbackChars, text.Length)]}";
		}
	}

	static async Task<string> ReadLimitedAsync(HttpContent content, CancellationToken ct)
	{
		await using var stream = await content.ReadAsStreamAsync(ct);
		using var buffer = new MemoryStream();
		var chunk = new byte[81920];
		int read;
		while (buffer.Length < MaxPageBytes && (read = await stream.ReadAsync(chunk, ct)) > 0)
			buffer.Write(chunk, 0, (int)Math.Min(read, MaxPageBytes - buffer.Length));

		var encoding = Encoding.UTF8;
		if (content.Headers.ContentType?.CharSet is { Length: > 0 } charset)
		{
			try
			{
				encoding = Encoding.GetEncoding(charset.Trim('"'));
			}
			catch (ArgumentException) { }
		}
		return encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
	}
}
