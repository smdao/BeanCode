using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Mcp;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace BeanCode.Sdk;

/// <summary>Whether an MCP server connected, and how many tools it gave.</summary>
/// <param name="ToolCount">How many tools the agent is offered (blocked ones are not counted).</param>
/// <param name="Tools">Every tool the server has, blocked or not, with its description and whether the server says it only reads.</param>
public sealed record McpServerStatus(string Name, bool Connected, int ToolCount, string? Error, IReadOnlyList<string>? ToolNames = null, IReadOnlyList<McpToolInfo>? Tools = null);

/// <summary>A tool of an MCP server, as a server's page lists it.</summary>
public sealed record McpToolInfo(string Name, string Description, bool ReadOnly);
