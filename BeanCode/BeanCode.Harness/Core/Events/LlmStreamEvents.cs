using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Events;

/// <summary>
/// The events <c>Turn</c> yields and <c>AgentLoop</c> consumes (<c>ServerLlmStreamEvent</c>,
/// <c>core/turn.ts:652-673</c>) as an abstract record + derived records. Only the 13 records of spec §Phase 0
/// exist; the remaining members of <see cref="LlmEventType"/> have no record (plan S-14).
/// </summary>
public abstract record ServerLlmStreamEvent
{
    public abstract LlmEventType Type { get; }

    // TODO(port): S-14 event records for ToolCallPreparation/ToolCallResponse/ToolCallConfirmation/Citation/HookSystemMessage/GoalSettlementFailed/StopHookLoop/GoalState — skipped because Phase 1 does not produce or consume them
}

/// <summary>One ordered display part of a content chunk: text or inline data.</summary>
public sealed record ServerLlmContentPart
{
    public string? Text { get; init; }

    public InlineData? InlineData { get; init; }
}

public sealed record ContentEvent(string Value, IReadOnlyList<ServerLlmContentPart>? Parts = null) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.Content;
}

/// <summary>A thought as <c>subject</c>/<c>description</c>, parsed from the model's thought text.</summary>
public sealed record ThoughtSummary(string Subject, string Description);

public sealed record ThoughtEvent(ThoughtSummary Value, string? Text = null) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.Thought;
}

public sealed record ToolCallRequestEvent(ToolCallRequestInfo Value, FunctionCall? FunctionCall = null) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.ToolCallRequest;
}

public sealed record RetryEvent(
    RetryInfo? RetryInfo = null,
    RetryDiagnostics? RetryDiagnostics = null,
    bool? IsContinuation = null,
    int? MaxOutputTokensEscalated = null) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.Retry;
}

public sealed record ModelFallbackEvent(string FromModel, string ToModel, int? StatusCode, int FallbackIndex) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.ModelFallback;
}

public sealed record LlmFinishedEventValue(string? Reason, UsageMetadata? UsageMetadata, string? FinishMessage = null);

public sealed record FinishedEvent(LlmFinishedEventValue Value) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.Finished;
}

public sealed record ErrorEvent(StructuredError Error) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.Error;
}

public sealed record UserCancelledEvent : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.UserCancelled;
}

/// <summary>The loop type is optional so call sites that cannot produce one (tests, fixtures) stay valid.</summary>
public sealed record LoopDetectedEvent(string? LoopType = null) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.LoopDetected;
}

public sealed record MaxSessionTurnsEvent : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.MaxSessionTurns;
}

public sealed record SessionTokenLimitExceededEvent(int CurrentTokens, int Limit, string Message) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.SessionTokenLimitExceeded;
}

public sealed record UserPromptSubmitBlockedEvent(string Reason, string OriginalPrompt) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.UserPromptSubmitBlocked;
}

public sealed record ChatCompressedEvent(ChatCompressionInfo? Value) : ServerLlmStreamEvent
{
    public override LlmEventType Type => LlmEventType.ChatCompressed;
}
