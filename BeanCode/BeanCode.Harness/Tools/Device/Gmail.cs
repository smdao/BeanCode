using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// Gmail as an in-process MCP server: put <see cref="CreateServer"/> in <c>AgentClientOptions.McpServers</c> under "gmail" and the
/// agent gets <c>mcp__gmail__search_emails</c>, <c>read_email</c>, <c>create_draft</c> and <c>send_email</c>. Searching and reading only
/// read, so they run without asking; a draft or a sent email asks the user first, like every tool that changes things.
/// The host signs the user in (OAuth with the <see cref="Scopes"/>) and supplies the access token.
/// </summary>
public static class Gmail
{
	public const string DefaultApi = "https://gmail.googleapis.com";

	/// <summary>The scopes the tools need.</summary>
	public static readonly IReadOnlyList<string> Scopes = GmailConnector.Scopes;

	/// <param name="accessToken">Returns a valid access token, refreshing it when needed.</param>
	/// <param name="http">The client to send requests with; a new one when null.</param>
	/// <param name="apiBase">The Gmail API address; a test server can stand in for it.</param>
	public static McpSdkServer CreateServer(Func<CancellationToken, Task<string>> accessToken, HttpClient? http = null, string apiBase = DefaultApi) =>
		GmailConnector.CreateServer(accessToken, http, apiBase);
}
