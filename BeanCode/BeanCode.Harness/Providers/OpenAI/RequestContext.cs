using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// Per-request converter state (<c>core/openaiContentGenerator/types.ts</c> <c>RequestContext</c>, reduced). One instance
/// per request: it holds the per-stream parsers and the buffers of one stream, so it must never be shared or reused
/// across requests, and concurrent streams must have distinct contexts (trap T-17, upstream issue #3516).
/// </summary>
public sealed class RequestContext
{
    public required string Model { get; init; }

    /// <summary>
    /// The effective output-token ceiling sent on the wire (<c>max_tokens</c>), set by the pipeline once the request is
    /// built. The converter cross-checks it against reported usage before treating incomplete tool-call JSON as
    /// max_tokens truncation (upstream issue 12970).
    /// </summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// Set by the converter (the provider's own finish reason, a <see cref="FinishReason"/> string) when it rewrites a
    /// finish_reason to <c>length</c> on incomplete tool-call JSON while that chunk's usage could not decide whether
    /// the response really hit the output limit. Under <c>stream_options.include_usage</c> usage arrives on a later
    /// <c>choices: []</c> chunk, so the pipeline settles the rewrite on the parked finish response before yielding it.
    /// One-shot: consumed by the pipeline.
    /// </summary>
    public string? PendingTruncationOverride { get; set; }

    /// <summary>The tool-call parser of this stream; required by <c>ConvertOpenAIChunkToLlm</c> (a fresh one per stream).</summary>
    public StreamingToolCallParser? ToolCallParser { get; set; }

    /// <summary>Parse <c>&lt;think&gt;…&lt;/think&gt;</c> in visible content into thought parts (plan A-16).</summary>
    public bool TaggedThinkingTags { get; init; }

    /// <summary>The tagged-thinking parser of this stream (streaming); absent for non-streaming parses.</summary>
    public TaggedThinkingParser? TaggedThinkingParser { get; set; }

    /// <summary>Media in tool results goes to a follow-up user message (upstream default true). Inert: media is skipped (S-20).</summary>
    public bool SplitToolMedia { get; init; } = true;

    public ToolResultContentFormat ToolResultContentFormat { get; init; } = ToolResultContentFormat.String;

    /// <summary>Fallback ids for tool calls without one (<c>call_{ts}_{rand}</c>); injectable for tests.</summary>
    public Func<string>? ToolCallIdFactory { get; init; }

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    // ---- per-stream mutable state --------------------------------------------------------------------------------

    /// <summary>Whether tagged-thinking parsing has emitted a thought part in this stream (later reasoning_content is then a duplicate).</summary>
    internal bool HasTaggedThinkingThought { get; set; }

    /// <summary>Buffered reasoning_content for tagged-thinking streams until it is known whether content emits tagged thoughts.</summary>
    internal string? PendingReasoningText { get; set; }

    /// <summary>Visible content buffered behind pending reasoning_content.</summary>
    internal List<Part>? PendingContentParts { get; set; }

    /// <summary>Parts held while a nameless tool call is unresolved (released at finish, or dropped if the call is malformed).</summary>
    internal List<Part>? PendingUntrustedResponseParts { get; set; }

    /// <summary>Estimated reasoning token units streamed so far (<c>reasoningDeltaState.emittedTokenUnits</c>).</summary>
    internal long ReasoningTokenUnits { get; set; }
}
