using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Text.Json.Nodes;

namespace BeanCode.Sdk;

/// <summary>The answer of a <see cref="CanUseToolCallback"/>: <see cref="PermissionResultAllow"/> or <see cref="PermissionResultDeny"/>.</summary>
public abstract record PermissionResult;

/// <summary>Let the tool run, optionally with changed arguments (like <c>PermissionResultAllow(updated_input=...)</c> in the Claude Agent SDK).</summary>
/// <param name="UpdatedInput">Arguments to run the tool with instead of the model's. Null keeps them.</param>
/// <param name="AlwaysAllow">Do not ask again for this tool until the conversation is replaced (like a permission update with the
/// <c>session</c> destination in the Claude Agent SDK).</param>
public sealed record PermissionResultAllow(JsonObject? UpdatedInput = null, bool AlwaysAllow = false) : PermissionResult;

/// <summary>Do not run the tool. <paramref name="Message"/> is given to the model as the reason.</summary>
/// <param name="Interrupt">Also stop the whole query, not just this call.</param>
/// <param name="Verbatim">
/// Give the model <paramref name="Message"/> as it is, as the whole result of the call, instead of "User declined to run the tool." followed by it. For a host that did not ask the user to decide the call
/// but is asking them in a message of its own, so the model must not read the refusal as the user's no. The call still counts as one that did not run.
/// </param>
public sealed record PermissionResultDeny(string Message = "", bool Interrupt = false, bool Verbatim = false) : PermissionResult;

/// <summary>What a permission request knows besides the tool name and its arguments.</summary>
/// <param name="ToolUseId">The call being decided; matches <see cref="ToolUseBlock.Id"/>.</param>
/// <param name="Title">A short question for a dialog, for example "Allow Edit?".</param>
/// <param name="Detail">The arguments as readable text, with a warning when the request follows content read from the web or a file.</param>
/// <param name="Reason">Why the tool needs approval: "tool changes things", "follows untrusted content" or a hook's reason. Null when it is the mode's rule.</param>
public sealed record ToolPermissionContext(string ToolUseId, string Title, string Detail, string? Reason = null);

/// <summary>
/// Called before a tool that needs approval runs, like <c>can_use_tool</c> in the Claude Agent SDK. It receives the tool's
/// name (<c>Write</c>, <c>mcp__files__list</c>), its arguments as a JSON object, and the context.
/// </summary>
public delegate Task<PermissionResult> CanUseToolCallback(string toolName, JsonObject toolInput, ToolPermissionContext context, CancellationToken cancellationToken);

/// <summary>A tool call that was not allowed, listed in <see cref="ResultMessage.PermissionDenials"/>.</summary>
public sealed record PermissionDenial(string ToolName, string ToolUseId, JsonObject ToolInput);
