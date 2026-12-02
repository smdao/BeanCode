using BeanCode.Sdk;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.Core.Agent;

/// <summary>Events the agent raises while it works, for the UI to display.</summary>
internal abstract record AgentEvent;

/// <summary>The loop is about to send the conversation to the model (once per round trip).</summary>
internal sealed record ModelCallStarted(int Turn) : AgentEvent;

internal sealed record ToolStarted(string CallId, string ToolName, string Summary, string Input, System.Text.Json.Nodes.JsonObject? InputJson = null) : AgentEvent;

/// <summary>A running tool reports what it is doing, e.g. "Downloading page" or "Waiting for your answer".</summary>
internal sealed record ToolProgress(string CallId, string Message, bool WaitingForUser = false) : AgentEvent;

internal sealed record ToolCompleted(string CallId, string ToolName, string Summary, bool Success, string? Error, int ResultLength, TimeSpan Duration, string Preview) : AgentEvent;

/// <summary>A helper agent started by Agent finished; a running skill ticks one of its steps for each.</summary>
internal sealed record HelperFinished(bool Success) : AgentEvent;

/// <summary>The tools sent with a model call (the loaded ones when lazy loading is on).</summary>
internal sealed record ToolsOffered(IReadOnlyList<string> Names, bool Lazy) : AgentEvent;

/// <summary>The answer shown so far is dropped because the model call is being repeated with more tools.</summary>
internal sealed record AnswerDiscarded : AgentEvent;

internal sealed record PlanUpdated(IReadOnlyList<PlanStep> Steps) : AgentEvent;

internal sealed record TextDelta(string Text) : AgentEvent;

/// <summary>A piece of what a reasoning model is thinking, before its answer.</summary>
internal sealed record ThinkingDelta(string Text) : AgentEvent;

internal sealed record Compacted(int TokensBefore, int TokensAfter) : AgentEvent;

/// <param name="LastCallUsage">Token counts reported by the model for its last call; null on Apple OS 26, which reports none.</param>
/// <param name="TotalInputTokens">Input tokens of every model call of the run, or null when the model reports none.</param>
internal sealed record AgentResult(IReadOnlyList<Source> Sources, string? StopReason, int ModelCalls, Microsoft.Extensions.AI.UsageDetails? LastCallUsage, long? TotalInputTokens = null, long? TotalOutputTokens = null);

/// <summary>Implemented by the app to show dialogs on behalf of tools.</summary>
internal interface IAgentHost
{
	Task<string?> AskUserAsync(string question, IReadOnlyList<string>? options, CancellationToken ct);

	Task<PermissionResult> CanUseToolAsync(string toolName, System.Text.Json.Nodes.JsonObject input, ToolPermissionContext context, CancellationToken ct);

	/// <summary>
	/// Lets one approval dialog be open at a time for this client, even when its tools (a helper's, the main conversation's) ask together. Each client has its own, so a session that waits for
	/// the user does not hold up another client: the app queues the dialogs of its clients itself.
	/// </summary>
	SemaphoreSlim ApprovalGate { get; }
}
