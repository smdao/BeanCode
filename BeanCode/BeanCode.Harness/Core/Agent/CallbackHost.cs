using BeanCode.Sdk;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>Answers AskUserQuestion and permission requests with the callbacks the host supplied; without them it declines.</summary>
sealed class CallbackHost(
	Func<string, IReadOnlyList<string>?, CancellationToken, Task<string?>>? ask,
	CanUseToolCallback? canUseTool,
	System.Collections.Concurrent.ConcurrentDictionary<string, byte> alwaysAllowed,
	SemaphoreSlim approvalGate) : IAgentHost
{
	public SemaphoreSlim ApprovalGate { get; } = approvalGate;

	public Task<string?> AskUserAsync(string question, IReadOnlyList<string>? options, CancellationToken ct) =>
		ask is null ? Task.FromResult<string?>(null) : ask(question, options, ct);

	public async Task<PermissionResult> CanUseToolAsync(string toolName, JsonObject input, ToolPermissionContext context, CancellationToken ct)
	{
		if (canUseTool is null)
			return new PermissionResultDeny("No approval handler is set, so the call was not allowed.");
		// "Always allow" for a skill is remembered for that skill only, like Claude Code's Skill(name) rule, not for every skill.
		var key = toolName == ToolNames.Skill && (input["skill"] ?? input["name"]) is JsonValue named && named.TryGetValue<string>(out var skill) && skill.Trim().TrimStart('/') is { Length: > 0 } name
			? $"{ToolNames.Skill}({name.ToLowerInvariant()})"
			: toolName;
		if (alwaysAllowed.ContainsKey(key))
			return new PermissionResultAllow();
		var result = await canUseTool(toolName, input, context, ct).ConfigureAwait(false);
		if (result is PermissionResultAllow { AlwaysAllow: true })
			alwaysAllowed[key] = 0;
		return result;
	}
}
