namespace BeanCode.Harness.Core.Chat;

/// <summary>Why a model stream was judged invalid (<c>core/invalid-stream-error.ts</c>); wire names are the upstream strings.</summary>
public enum InvalidStreamErrorType
{
    NO_FINISH_REASON,
    NO_RESPONSE_TEXT,
    NO_TOOL_RESULT_PROGRESS,
    NO_TOOL_RESULT_PROGRESS_MAX_TOKENS,
    PROTOCOL_TAG_LEAK,
    MALFORMED_TOOL_CALL,
    UPSTREAM_DEGRADED_RESPONSE,
}

/// <summary>Signals invalid model stream content that should be retried (<c>InvalidStreamError</c>).</summary>
public sealed class InvalidStreamError(string message, InvalidStreamErrorType type) : Exception(message)
{
    public InvalidStreamErrorType Type { get; } = type;
}
