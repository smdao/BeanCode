using System.Text.Json;
using System.Text.Json.Nodes;
using BeanCode.Harness.Skills.Plugins;

namespace BeanCode.Sdk;

/// <summary>
/// A plugin of the Anthropic Directory, Claude Code's built-in marketplace (<c>anthropic-plugin-directory</c>): its public catalog lists plugins
/// kept in git repositories, each at the commit it lists (the reviewed one, when it was reviewed). Every listing with a repository is kept,
/// as Claude Code lists them.
/// </summary>
/// <param name="Id">The catalog's id (<c>plugin_…</c>).</param>
/// <param name="Name">The plugin's name: what it is installed as (<c>NAME@anthropic-plugin-directory</c>).</param>
/// <param name="RepositoryUrl">The git repository.</param>
/// <param name="Path">The plugin's folder in the repository; null for the whole repository.</param>
/// <param name="Commit">The commit the directory lists: the one installed.</param>
public sealed record DirectoryListing(string Id, string Name, string? Summary, string? Description, string? Version, string? Publisher, string RepositoryUrl,
	string? Path, string? Commit, string? Homepage)
{
	/// <summary>
	/// Claude Code's "reviewer marked" listing: its review is done, by Anthropic for a repository of the <c>anthropics</c> GitHub account, or
	/// by a partner for an <c>https://</c> repository (not <c>ssh.github.com</c>). Only these replace a marketplace's plugin of the same source.
	/// </summary>
	public bool Reviewed { get; init; }

	/// <summary>The plugin's id once installed.</summary>
	public string PluginId => Name + "@" + PluginDirectory.MarketplaceName;
}

/// <summary>One page of the Anthropic Directory; <see cref="NextPage"/> is null after the last.</summary>
public sealed record DirectoryPage(IReadOnlyList<DirectoryListing> Listings, string? NextPage);

/// <summary>The Anthropic Directory's public catalog (<c>GET https://api.anthropic.com/api/directory/plugins</c>, no sign-in), read as Claude Code reads it.</summary>
public static class PluginDirectory
{
	/// <summary>The marketplace name its plugins are installed under.</summary>
	public const string MarketplaceName = "anthropic-plugin-directory";

	/// <summary>How the screens name it.</summary>
	public const string DisplayName = "Anthropic Directory";

	const string CatalogUrl = "https://api.anthropic.com/api/directory/plugins";
	const int PageSize = 25;
	const int RequestsPerPage = 3;
	internal const string StoreFile = "directory.json";

	public static bool IsDirectory(string marketplace) => marketplace.Equals(MarketplaceName, StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// The next listings after <paramref name="page"/> (null: the first): up to 25 kept ones, asking at most three times, as Claude Code does.
	/// </summary>
	/// <exception cref="PluginException">The catalog could not be reached or read.</exception>
	public static async Task<DirectoryPage> PageAsync(string? page, CancellationToken cancellationToken = default)
	{
		var kept = new List<DirectoryListing>();
		var next = page;
		using var http = Client();
		for (var request = 0; request < RequestsPerPage && (request == 0 || next is not null) && kept.Count < PageSize; request++)
		{
			var url = $"{CatalogUrl}?limit={PageSize}&visibility=public" + (next is null ? "" : "&page=" + Uri.EscapeDataString(next));
			var root = await GetAsync(http, url, cancellationToken).ConfigureAwait(false);
			foreach (var item in root["data"] as JsonArray ?? [])
				if (item is JsonObject listing && Read(listing) is { } read)
					kept.Add(read);
			next = PluginJson.String(root, "next_page") is { Length: > 0 } token ? token : null;
		}
		return new DirectoryPage(kept, next);
	}

	/// <summary>One listing by the catalog's id, as it is now; null when the catalog no longer keeps it.</summary>
	/// <exception cref="PluginException">The catalog could not be reached or read.</exception>
	public static async Task<DirectoryListing?> GetAsync(string id, CancellationToken cancellationToken = default)
	{
		using var http = Client();
		return Read(await GetAsync(http, $"{CatalogUrl}/{Uri.EscapeDataString(id)}", cancellationToken).ConfigureAwait(false));
	}

	static HttpClient Client()
	{
		var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
		http.DefaultRequestHeaders.UserAgent.ParseAdd("beancode");
		return http;
	}

	static async Task<JsonObject> GetAsync(HttpClient http, string url, CancellationToken ct)
	{
		HttpResponseMessage response;
		try
		{
			response = await http.GetAsync(url, ct).ConfigureAwait(false);
		}
		catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
		{
			throw new PluginException("it could not be reached; check your network connection");
		}
		using (response)
		{
			var status = (int)response.StatusCode;
			if (status == 429 || status >= 500)
				throw new PluginException("it is temporarily unavailable; try again shortly");
			if (status >= 400)
				throw new PluginException($"the request failed (HTTP {status})");
			try
			{
				return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject
					?? throw new PluginException("it returned a response BeanCode could not read");
			}
			catch (JsonException)
			{
				throw new PluginException("it returned a response BeanCode could not read");
			}
		}
	}

	/// <summary>A listing Claude Code would offer: a git repository whose review is done; null otherwise.</summary>
	internal static DirectoryListing? Read(JsonObject item)
	{
		if (PluginJson.String(item, "id") is not { Length: > 0 } id || PluginJson.String(item, "name") is not { Length: > 0 } name)
			return null;
		// As Claude Code skips them: not offered for Claude Code, no listed commit, an address or folder it does not install from.
		if (item["surfaces"] is JsonArray { Count: > 0 } surfaces && !surfaces.Any(v => v?.GetValue<string>() == "claude_code"))
			return null;
		if (item["source"] is not JsonObject source || PluginJson.String(source, "type") != "directory" || source["repository"] is not JsonObject repository
			|| PluginJson.String(repository, "url") is not { Length: > 0 } url || GitHubRepo(url) is null && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
			|| PluginJson.String(repository, "reviewed_commit") is not { Length: > 0 })
			return null;
		if (PluginJson.String(repository, "path") is { } folder && (folder.Contains("..", StringComparison.Ordinal) || folder.StartsWith('/') || folder.Contains('\\')))
			return null;
		var review = item["checks"]?["review"] as JsonObject;
		var reviewed = PluginJson.String(review, "state") == "done" && (review?["by"] as JsonObject is { } by ? PluginJson.String(by, "type") : null) switch
		{
			"anthropic" => GitHubRepo(url)?.StartsWith("anthropics/", StringComparison.Ordinal) == true,
			"partner" => GitHubRepo(url) is not null || (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(url, UriKind.Absolute, out var u) && !u.Host.Equals("ssh.github.com", StringComparison.OrdinalIgnoreCase)),
			_ => false,
		};
		return new DirectoryListing(id, name, PluginJson.String(item, "summary"), PluginJson.String(item, "description"),
			item["release"] is JsonObject release ? PluginJson.String(release, "version") : null,
			item["publisher"] is JsonObject publisher ? PluginJson.String(publisher, "name") : null,
			url, PluginJson.String(repository, "path") is { Length: > 0 } path ? path.Trim('/') : null, PluginJson.String(repository, "reviewed_commit"),
			item["links"] is JsonObject links ? PluginJson.String(links, "documentation") : null)
		{
			Reviewed = reviewed,
		};
	}

	const string CacheFile = "plugin-directory-cache.json";
	static readonly TimeSpan CacheAge = TimeSpan.FromHours(1);
	const int AllPageSize = 100;
	const int MaxPages = 100;

	/// <summary>
	/// Every listing of the directory, in its order (most used first), as Claude Code keeps it: read whole and cached in
	/// <c>plugins/plugin-directory-cache.json</c> for an hour. A cache older than that is read again; when that fails, the old one is used.
	/// </summary>
	/// <exception cref="PluginException">The catalog could not be read and there is no cache.</exception>
	public static async Task<IReadOnlyList<DirectoryListing>> AllAsync(string pluginsFolder, CancellationToken cancellationToken = default)
	{
		var file = System.IO.Path.Combine(pluginsFolder, CacheFile);
		var cached = PluginJson.ReadObject(file, out _);
		List<DirectoryListing>? old = null;
		if (cached?["listings"] is JsonArray kept)
		{
			old = [.. kept.OfType<JsonObject>().Select(Read).OfType<DirectoryListing>()];
			if (DateTimeOffset.TryParse(PluginJson.String(cached, "fetchedAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
				&& DateTimeOffset.UtcNow - at < CacheAge && old.Count > 0)
				return old;
		}
		try
		{
			var raw = new JsonArray();
			var all = new List<DirectoryListing>();
			string? next = null;
			using var http = Client();
			for (var page = 0; page < MaxPages; page++)
			{
				var url = $"{CatalogUrl}?limit={AllPageSize}&visibility=public" + (next is null ? "" : "&page=" + Uri.EscapeDataString(next));
				var root = await GetAsync(http, url, cancellationToken).ConfigureAwait(false);
				foreach (var item in root["data"] as JsonArray ?? [])
					if (item is JsonObject listing && Read(listing) is { } read && !all.Any(l => l.Id == read.Id))
					{
						all.Add(read);
						raw.Add(Slim(listing));
					}
				next = PluginJson.String(root, "next_page") is { Length: > 0 } token ? token : null;
				if (next is null)
					break;
			}
			try
			{
				Directory.CreateDirectory(pluginsFolder);
				PluginJson.WriteAtomic(file, new JsonObject { ["schemaVersion"] = 1, ["fetchedAt"] = PluginJson.Now(), ["listings"] = raw });
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
			}
			return all;
		}
		catch (PluginException) when (old is { Count: > 0 })
		{
			return old;
		}
	}

	/// <summary>The fields a listing is read from, without the rest (the catalog's rows are large).</summary>
	static JsonObject Slim(JsonObject item)
	{
		var slim = new JsonObject();
		foreach (var key in new[] { "id", "name", "summary", "description", "release", "publisher", "links", "source", "checks" })
			if (item[key] is { } value)
				slim[key] = value.DeepClone();
		return slim;
	}

	/// <summary>"owner/repo" (lower case) of a GitHub address (https, ssh or <c>git@github.com:</c>); null for another host.</summary>
	static string? GitHubRepo(string url)
	{
		var m = System.Text.RegularExpressions.Regex.Match(url.Trim(), @"^(?:(?:https?|git|git\+https?|ssh|git\+ssh)://(?:[^@/]+@)?(?:www\.)?(?:github\.com|ssh\.github\.com)(?::\d+)?/|git@github\.com:)([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+?)(?:\.git)?/?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
	}

	/// <summary>The listing as a marketplace entry: a <c>git-subdir</c> source at the listed commit.</summary>
	internal static JsonObject EntryJson(DirectoryListing listing)
	{
		var source = new JsonObject { ["source"] = "git-subdir", ["url"] = listing.RepositoryUrl, ["path"] = listing.Path ?? "" };
		if (listing.Commit is { } commit)
			source["sha"] = commit;
		var entry = new JsonObject { ["name"] = listing.Name, ["source"] = source, ["directoryId"] = listing.Id };
		if ((listing.Summary ?? listing.Description) is { } description)
			entry["description"] = description;
		if (listing.Version is { } version)
			entry["version"] = version;
		if (listing.Publisher is { } publisher)
			entry["author"] = new JsonObject { ["name"] = publisher };
		if (listing.Homepage is { } homepage)
			entry["homepage"] = homepage;
		return entry;
	}

	/// <summary>Keeps the listing of a plugin installed from the directory (<c>plugins/directory.json</c>), for updates and the plugin's page.</summary>
	internal static void Remember(string pluginsFolder, DirectoryListing listing)
	{
		var file = System.IO.Path.Combine(pluginsFolder, StoreFile);
		var root = PluginJson.ReadObject(file, out _) ?? new JsonObject();
		root[listing.Name] = EntryJson(listing);
		PluginJson.WriteAtomic(file, root);
	}

	/// <summary>The kept entry of a plugin installed from the directory; null when there is none.</summary>
	internal static JsonObject? Remembered(string pluginsFolder, string name) =>
		PluginJson.ReadObject(System.IO.Path.Combine(pluginsFolder, StoreFile), out _)?[name] as JsonObject;
}
