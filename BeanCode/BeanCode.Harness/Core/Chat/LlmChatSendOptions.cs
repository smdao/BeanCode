namespace BeanCode.Harness.Core.Chat;

/// <summary>Per-send options (<c>LlmChatSendOptions</c>, <c>core/llm-chat.ts:735-758</c>), reduced to what Phase 1 uses.</summary>
public sealed record LlmChatSendOptions
{
    /// <summary>Internal identity for the user prompt added to model history.</summary>
    public string? PromptId { get; init; }

    // TODO(port): S-12 LlmChatSendOptions.onPreparedRequest/onModelRequestDispatched/preparedRequest/disableModelFallbacks/retractDeliveredOutputOnRetry/suppressedHookContext — skipped because prepared requests and hosted-harness durability are out of scope
}
