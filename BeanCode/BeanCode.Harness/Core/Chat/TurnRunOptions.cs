using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Chat;

/// <summary>A chunk's parsed text and metadata, before its events are yielded (<c>TurnRunOptions.onChunk</c>).</summary>
public sealed record TurnChunk(string Text, string ThoughtText, string? ResponseId, UsageMetadata? UsageMetadata);

/// <summary>Options for one <see cref="Turn.RunAsync"/> a surface sends on its own chat (<c>core/turn.ts:757-776</c>).</summary>
public sealed class TurnRunOptions
{
    /// <summary>Request fields the round sends: only <c>Tools</c> and <c>MaxOutputTokens</c> are used.</summary>
    public GenerateContentConfig? RequestConfig { get; init; }

    /// <summary>
    /// Propagate request and stream errors unchanged, including rejections caused by cancellation. If a stream
    /// event arrives with a cancelled token, the turn yields <c>UserCancelled</c> instead.
    /// </summary>
    public bool ThrowErrors { get; init; }

    /// <summary>The stream is ready to iterate after send-time preparation.</summary>
    public Action? OnStreamReady { get; init; }

    /// <summary>Each chunk's parsed text and metadata, before its events are yielded.</summary>
    public Action<TurnChunk>? OnChunk { get; init; }
}
