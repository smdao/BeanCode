using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;
namespace BeanCode.Sdk;

/// <summary>
/// The web search engines the SDK ships with, as <see cref="ISearchProvider"/>s for <c>AgentClientOptions.SearchProvider</c>.
/// DuckDuckGo needs no key but is meant for development; the others need a key or the address of a server.
/// </summary>
public static class SearchProviders
{
	public static ISearchProvider DuckDuckGo() => new DuckDuckGoSearchProvider();

	public static ISearchProvider Tavily(string apiKey) => new TavilySearchProvider(apiKey);

	public static ISearchProvider Brave(string apiKey) => new BraveSearchProvider(apiKey);

	public static ISearchProvider SearXng(string baseUrl) => new SearXngSearchProvider(baseUrl);
}
