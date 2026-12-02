using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using System.Text.Json.Nodes;

namespace BeanCode.Harness.Core.Agent;

/// <summary>Runs the callbacks of one hook event and merges what they return.</summary>
internal static class HookRunner
{
	static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

	/// <summary>
	/// Calls every callback whose matcher selects <paramref name="toolName"/> (any tool when it is null), in order.
	/// A deny, or Continue = false, ends the chain; changed input is given to the next callback. A callback that throws or
	/// runs too long is skipped: a faulty observer must not break the agent.
	/// </summary>
	public static async Task<HookOutput> RunAsync<TInput>(
		IReadOnlyList<HookMatcher<TInput>>? matchers, TInput input, string? toolName, string? toolUseId,
		Func<TInput, JsonObject, TInput>? replaceInput, CancellationToken ct) where TInput : HookInput
	{
		if (matchers is not { Count: > 0 })
			return HookOutput.Proceed;

		HookPermission? decision = null;
		string? reason = null;
		JsonObject? updated = null;
		var context = new List<string>();
		var current = input;

		foreach (var matcher in matchers)
		{
			if (toolName is not null && !ToolNames.MatcherSelects(matcher.Matcher, toolName))
				continue;
			foreach (var hook in matcher.Hooks)
			{
				HookOutput? output;
				try
				{
					using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
					timeout.CancelAfter(matcher.Timeout ?? DefaultTimeout);
					output = await hook(current, toolUseId, timeout.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (ct.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception)
				{
					continue;
				}
				if (output is null)
					continue;

				if (output.UpdatedInput is { } changed)
				{
					updated = changed;
					if (replaceInput is not null)
						current = replaceInput(current, changed);
				}
				if (output.AdditionalContext is { Length: > 0 } extra)
					context.Add(extra);
				if (!output.Continue)
					return Merge(HookPermission.Deny, output.StopReason ?? output.PermissionDecisionReason, updated, context, false, output.StopReason);
				if (output.PermissionDecision is { } d && (decision is null || Rank(d) > Rank(decision.Value)))
				{
					decision = d;
					reason = output.PermissionDecisionReason;
				}
				if (decision == HookPermission.Deny)
					return Merge(decision, reason, updated, context, true, null);
			}
		}
		return Merge(decision, reason, updated, context, true, null);
	}

	static int Rank(HookPermission permission) => permission switch
	{
		HookPermission.Deny => 3,
		HookPermission.Ask => 2,
		_ => 1,
	};

	static HookOutput Merge(HookPermission? decision, string? reason, JsonObject? updated, List<string> context, bool proceed, string? stopReason) => new()
	{
		PermissionDecision = decision,
		PermissionDecisionReason = reason,
		UpdatedInput = updated,
		AdditionalContext = context.Count == 0 ? null : string.Join("\n", context),
		Continue = proceed,
		StopReason = stopReason,
	};
}
