using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Mcp;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace BeanCode.Sdk;

/// <summary>An MCP (Model Context Protocol) server the agent can use. Its tools appear as <c>mcp__SERVER__TOOL</c>.</summary>
public abstract record McpServerConfig;

/// <summary>A server reached over HTTP (streamable HTTP or SSE).</summary>
/// <param name="OAuth">Sign-in for a server that asks for it (the MCP authorization flow that Claude's connectors use): the client
/// registers itself with the server's sign-in service and opens its page; the host shows that page and returns the code.</param>
/// <param name="ToolRules">Per tool, by the tool's own name: <c>ask</c> (always asks before it runs), <c>allow</c> (never asks) or <c>block</c> (the agent
/// is not offered it). A tool with no rule follows the server: one marked read-only runs without asking, the others ask.</param>
public sealed record McpHttpServer(string Url, IReadOnlyDictionary<string, string>? Headers = null, McpOAuth? OAuth = null, IReadOnlyDictionary<string, string>? ToolRules = null) : McpServerConfig;

/// <summary>
/// A server started as a program on this machine, which talks over its standard input and output (stdio), like the <c>command</c> servers of
/// Claude Code's <c>.mcp.json</c>. It runs while the client lives and is stopped when the client is disposed. Computers only: a phone cannot start programs.
/// </summary>
/// <param name="Command">The program, found on the PATH or given with its path.</param>
/// <param name="Args">Its arguments, each passed as it is.</param>
/// <param name="Env">Environment variables added to the ones it inherits.</param>
/// <param name="Cwd">The folder it runs in; null: the current folder.</param>
public sealed record McpStdioServer(string Command, IReadOnlyList<string>? Args = null, IReadOnlyDictionary<string, string>? Env = null, string? Cwd = null) : McpServerConfig;

/// <summary>How a host signs the user in to an MCP server that needs it.</summary>
/// <param name="RedirectUri">Where the sign-in page sends the code, for example <c>myapp://oauth/callback</c>.</param>
/// <param name="Authorize">Shows the sign-in page (first URI) and returns the code that came back to the redirect URI (second), or null when the user cancelled.</param>
/// <param name="TokenCache">Keeps the tokens between runs of the program, so the user signs in once.</param>
public sealed record McpOAuth(Uri RedirectUri, Func<Uri, Uri, CancellationToken, Task<string?>> Authorize, ITokenCache? TokenCache = null, string ClientName = "CrewDaemon");

/// <summary>
/// A server that lives inside your program: its tools are plain <see cref="AIFunction"/>s (use <c>AIFunctionFactory.Create</c>), like
/// <c>create_sdk_mcp_server</c> in the Claude Agent SDK. They appear as <c>mcp__NAME__TOOL</c>, so <c>AllowedTools</c>, <c>DisallowedTools</c> and hook
/// matchers treat them like any MCP tool.
/// </summary>
public sealed record McpSdkServer(IReadOnlyList<AIFunction> Tools) : McpServerConfig
{
	public McpSdkServer(params AIFunction[] tools) : this((IReadOnlyList<AIFunction>)tools)
	{
	}
}

