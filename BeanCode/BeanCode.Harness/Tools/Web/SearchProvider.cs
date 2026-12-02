using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Html.Parser;

namespace BeanCode.Sdk;

public sealed record SearchResult(string Title, string Url, string Snippet);

public interface ISearchProvider
{
	string Name { get; }

	Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, string? site, CancellationToken ct);
}
