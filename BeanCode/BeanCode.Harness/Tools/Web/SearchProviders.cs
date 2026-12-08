using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Html.Parser;

namespace BeanCode.Harness.Tools;

/// <summary>Scrapes DuckDuckGo's HTML page. Unofficial and for development only: it can break or be blocked at any time.</summary>
internal sealed class DuckDuckGoSearchProvider : ISearchProvider
{
	public string Name => "DuckDuckGo";

	public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, string? site, CancellationToken ct)
	{
		var q = string.IsNullOrWhiteSpace(site) ? query : $"{query} site:{site}";
		using var content = new FormUrlEncodedContent([new("q", q), new("kl", "wt-wt")]);
		using var response = await Http.Client.PostAsync("https://html.duckduckgo.com/html/", content, ct);
		response.EnsureSuccessStatusCode();
		var html = await response.Content.ReadAsStringAsync(ct);

		var document = new HtmlParser().ParseDocument(html);
		var results = new List<SearchResult>();
		foreach (var item in document.QuerySelectorAll(".result"))
		{
			if (item.ClassList.Contains("result--ad"))
				continue;
			var link = item.QuerySelector("a.result__a");
			var url = UnwrapRedirect(link?.GetAttribute("href"));
			if (link is null || url is null)
				continue;
			var snippet = item.QuerySelector(".result__snippet")?.TextContent ?? "";
			results.Add(new SearchResult(link.TextContent.Trim(), url, snippet.Trim()));
			if (results.Count >= maxResults)
				break;
		}
		return results;
	}

	// Result links look like //duckduckgo.com/l/?uddg=<encoded target>&rut=...
	static string? UnwrapRedirect(string? href)
	{
		if (string.IsNullOrEmpty(href))
			return null;
		if (href.StartsWith("//"))
			href = "https:" + href;
		if (!Uri.TryCreate(href, UriKind.Absolute, out var uri))
			return null;
		if (uri.Host.EndsWith("duckduckgo.com") && uri.AbsolutePath.StartsWith("/l/"))
		{
			var target = System.Web.HttpUtility.ParseQueryString(uri.Query)["uddg"];
			return Uri.TryCreate(target, UriKind.Absolute, out var t) && t.Scheme is "http" or "https" ? t.ToString() : null;
		}
		return uri.Scheme is "http" or "https" && !uri.Host.EndsWith("duckduckgo.com") ? uri.ToString() : null;
	}
}

internal sealed class TavilySearchProvider(string apiKey) : ISearchProvider
{
	public string Name => "Tavily";

	public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, string? site, CancellationToken ct)
	{
		var body = new JsonObject { ["query"] = query, ["max_results"] = maxResults };
		if (!string.IsNullOrWhiteSpace(site))
			body["include_domains"] = new JsonArray(site);

		using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search") { Content = JsonContent.Create(body) };
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
		using var response = await Http.Client.SendAsync(request, ct);
		await EnsureSuccess(response, ct);

		using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
		return ReadResults(doc.RootElement, "results", "content");
	}

	internal static IReadOnlyList<SearchResult> ReadResults(JsonElement root, string arrayName, string snippetName)
	{
		if (!root.TryGetProperty(arrayName, out var items) || items.ValueKind != JsonValueKind.Array)
			return [];
		return [.. items.EnumerateArray().Select(i => new SearchResult(
			Get(i, "title"),
			Get(i, "url"),
			StripTags(Get(i, snippetName))))
			.Where(r => r.Url.Length > 0)];
	}

	internal static string Get(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

	internal static string StripTags(string text) =>
		System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", ""));

	internal static async Task EnsureSuccess(HttpResponseMessage response, CancellationToken ct)
	{
		if (response.IsSuccessStatusCode)
			return;
		var detail = (int)response.StatusCode switch
		{
			401 or 403 => "invalid or missing API key",
			429 => "rate limit or quota exceeded",
			_ => (await response.Content.ReadAsStringAsync(ct)).Trim(),
		};
		throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {(detail.Length > 200 ? detail[..200] : detail)}");
	}
}

internal sealed class BraveSearchProvider(string apiKey) : ISearchProvider
{
	public string Name => "Brave";

	public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, string? site, CancellationToken ct)
	{
		var q = string.IsNullOrWhiteSpace(site) ? query : $"{query} site:{site}";
		var url = $"https://api.search.brave.com/res/v1/web/search?q={Uri.EscapeDataString(q)}&count={maxResults}";
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		request.Headers.Add("X-Subscription-Token", apiKey);
		request.Headers.Accept.ParseAdd("application/json");
		using var response = await Http.Client.SendAsync(request, ct);
		await TavilySearchProvider.EnsureSuccess(response, ct);

		using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
		return doc.RootElement.TryGetProperty("web", out var web)
			? TavilySearchProvider.ReadResults(web, "results", "description")
			: [];
	}
}

internal sealed class SearXngSearchProvider(string baseUrl) : ISearchProvider
{
	public string Name => "SearXNG";

	public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, string? site, CancellationToken ct)
	{
		var q = string.IsNullOrWhiteSpace(site) ? query : $"{query} site:{site}";
		var url = $"{baseUrl.TrimEnd('/')}/search?q={Uri.EscapeDataString(q)}&format=json";
		using var response = await Http.Client.GetAsync(url, ct);
		await TavilySearchProvider.EnsureSuccess(response, ct);

		using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
		return [.. TavilySearchProvider.ReadResults(doc.RootElement, "results", "content").Take(maxResults)];
	}
}
