namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// The conversation <c>Turn</c> sends on (the surface of upstream's <c>LlmChat</c> that <c>Turn</c> uses).
/// <c>LlmChat</c> (WP5) implements it; tests use scripted fakes.
/// </summary>
public interface ILlmChat
{
    /// <summary>
    /// Sends a message to the model and returns the response events. The returned task completes once the
    /// request is established; failures while iterating surface from the enumerator (see D-01).
    /// </summary>
    /// <param name="model">The model id.</param>
    /// <param name="parameters">The message parts and request config.</param>
    /// <param name="promptId">The prompt id the send belongs to.</param>
    /// <param name="options">Per-send options, or <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels the request and the stream.</param>
    Task<IAsyncEnumerable<StreamEvent>> SendMessageStreamAsync(
        string model,
        SendMessageParameters parameters,
        string promptId,
        LlmChatSendOptions? options,
        CancellationToken cancellationToken);

    // TODO(port): S-13 ILlmChat.maybeIncludeSchemaDepthContext/getHistoryTailShallow/getHistoryLength — skipped because Turn's error diagnostics (reportError) and the schema-depth hint are not ported
}
