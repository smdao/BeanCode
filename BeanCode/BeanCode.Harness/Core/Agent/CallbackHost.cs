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
		if (alwaysAllowed.ContainsKey(toolName))
			return new PermissionResultAllow();
		var result = await canUseTool(toolName, input, context, ct).ConfigureAwait(false);
		if (result is PermissionResultAllow { AlwaysAllow: true })
			alwaysAllowed[toolName] = 0;
		return result;
	}
}
