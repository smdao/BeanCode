using System.Text.Json.Serialization;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Chat;

public enum StreamEventType
{
    /// <summary>A regular content chunk from the API.</summary>
    [JsonStringEnumMemberName("chunk")] Chunk,
    /// <summary>A retry is about to happen: discard any partial content of the attempt that just failed.</summary>
    [JsonStringEnumMemberName("retry")] Retry,
    /// <summary>An automatic compression pass succeeded at the start of the stream.</summary>
    [JsonStringEnumMemberName("compressed")] Compressed,
    /// <summary>The system is switching to the next fallback model.</summary>
    [JsonStringEnumMemberName("model_fallback")] ModelFallback,
}

/// <summary>Information about a model fallback transition (<c>ModelFallbackInfo</c>).</summary>
public sealed record ModelFallbackInfo(string FromModel, string ToModel, int? StatusCode, int FallbackIndex);

/// <summary>What <c>LlmChat.SendMessageStreamAsync</c> yields (<c>StreamEvent</c>, <c>core/llm-chat.ts:616-662</c>).</summary>
public abstract record StreamEvent
{
    public abstract StreamEventType Type { get; }
}

public sealed record ChunkStreamEvent(GenerateContentResponse Value) : StreamEvent
{
    public override StreamEventType Type => StreamEventType.Chunk;
}

public sealed record RetryStreamEvent(
    RetryInfo? RetryInfo = null,
    RetryDiagnostics? RetryDiagnostics = null,
    bool? IsContinuation = null,
    int? MaxOutputTokensEscalated = null) : StreamEvent
{
    public override StreamEventType Type => StreamEventType.Retry;
}

public sealed record CompressedStreamEvent(ChatCompressionInfo Info) : StreamEvent
{
    public override StreamEventType Type => StreamEventType.Compressed;
}

public sealed record ModelFallbackStreamEvent(ModelFallbackInfo Info) : StreamEvent
{
    public override StreamEventType Type => StreamEventType.ModelFallback;
}
