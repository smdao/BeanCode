using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Events;

/// <summary>All 21 members of upstream's <c>LlmEventType</c> (<c>core/turn.ts:79-103</c>) with their wire strings.</summary>
public enum LlmEventType
{
    [JsonStringEnumMemberName("content")] Content,
    [JsonStringEnumMemberName("tool_call_request")] ToolCallRequest,
    [JsonStringEnumMemberName("tool_call_preparation")] ToolCallPreparation,
    [JsonStringEnumMemberName("tool_call_response")] ToolCallResponse,
    [JsonStringEnumMemberName("tool_call_confirmation")] ToolCallConfirmation,
    [JsonStringEnumMemberName("user_cancelled")] UserCancelled,
    [JsonStringEnumMemberName("error")] Error,
    [JsonStringEnumMemberName("chat_compressed")] ChatCompressed,
    [JsonStringEnumMemberName("thought")] Thought,
    [JsonStringEnumMemberName("max_session_turns")] MaxSessionTurns,
    [JsonStringEnumMemberName("session_token_limit_exceeded")] SessionTokenLimitExceeded,
    [JsonStringEnumMemberName("finished")] Finished,
    [JsonStringEnumMemberName("loop_detected")] LoopDetected,
    [JsonStringEnumMemberName("citation")] Citation,
    [JsonStringEnumMemberName("retry")] Retry,
    [JsonStringEnumMemberName("hook_system_message")] HookSystemMessage,
    [JsonStringEnumMemberName("goal_settlement_failed")] GoalSettlementFailed,
    [JsonStringEnumMemberName("user_prompt_submit_blocked")] UserPromptSubmitBlocked,
    [JsonStringEnumMemberName("stop_hook_loop")] StopHookLoop,
    [JsonStringEnumMemberName("goal_state")] GoalState,
    /// <summary>The system switched to a fallback model after the primary exhausted retries on a capacity error.</summary>
    [JsonStringEnumMemberName("model_fallback")] ModelFallback,
}
