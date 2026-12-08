using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Events;

/// <summary>
/// A tool call the model asked for (<c>ToolCallRequestInfo</c>, <c>core/turn.ts:220-253</c>).
/// </summary>
/// <remarks>
/// A reference type with a settable <see cref="WasOutputTruncated"/> ON PURPOSE: <c>Turn</c> flips it on
/// request objects it already yielded (<c>turn.ts:979-983</c>, trap T-08). Equality is by reference (like the JS
/// objects it mirrors): the agent loop and scheduler key their bookkeeping by request identity, and two calls
/// that merely look alike must stay distinct.
/// </remarks>
public sealed record ToolCallRequestInfo
{
    public required string CallId { get; init; }

    /// <summary>
    /// Original tool-call id emitted by the provider/model. When present it is the idempotency key for
    /// suppressing duplicate provider tool calls.
    /// </summary>
    public string? ProviderCallId { get; init; }

    public required string Name { get; init; }

    public required JsonObject Args { get; init; }

    public bool IsClientInitiated { get; init; }

    public required string PromptId { get; init; }

    public string? ResponseId { get; init; }

    /// <summary>Set to true when the LLM response was truncated due to max_tokens. Mutated by <c>Turn</c>.</summary>
    public bool WasOutputTruncated { get; set; }

    /// <summary>
    /// True when this call's arguments arrived unterminated and were repaired into shape, but the output token
    /// limit was not what cut them (<c>incomplete-tool-call-args.ts</c>).
    /// </summary>
    public bool HadIncompleteArguments { get; init; }

    /// <summary>
    /// Provenance of this request. Only set by in-process callers; never read from or written to JSON (T-01).
    /// Consumers use <see cref="EffectiveOrigin"/>.
    /// </summary>
    [JsonIgnore]
    public ToolExecutionOrigin? ExecutionOrigin { get; init; }

    /// <summary>The origin a consumer must act on: a missing origin is <see cref="ToolExecutionOrigin.Model"/>.</summary>
    [JsonIgnore]
    public ToolExecutionOrigin EffectiveOrigin => ExecutionOrigin ?? ToolExecutionOrigin.Model;

    public bool Equals(ToolCallRequestInfo? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    // TODO(port): S-08 ToolCallRequestInfo.goalContext/parentCallId/source/codeModeAllowedToolNames — skipped because goals and code-mode are spec non-goals
}
