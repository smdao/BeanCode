using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// The response tag of <c>core/stream-transport-retry.ts</c> (<c>markFlushedToolCallPark</c> /
/// <c>isFlushedToolCallPark</c>) and the stream retry allow-list and predicates (<c>isRetryableStreamTransportError</c>,
/// <c>isRetryableStatuslessUpstreamError</c>).
/// </summary>
/// <remarks>
/// A parked tool-call finish that the pipeline's error-path flush released is tagged here. The pipeline decides whether
/// to release from its own view of what it yielded, which can include chunks the chat layer's protocol-tag suppression
/// withholds; the tag lets the chat's send loop — the only place that knows what actually reached the caller — decline to
/// count a release with no delivered content behind it. A side table rather than a field on the response, as upstream.
/// </remarks>
public static class StreamTransportRetry
{
    private static readonly ConditionalWeakTable<GenerateContentResponse, object> FlushedToolCallParks = new();

    /// <summary>
    /// The socket-level failures a stream may be replayed or continued after (<c>RETRYABLE_STREAM_TRANSPORT_CODES</c>).
    /// The upstream <c>UND_ERR_*</c> codes collapse into these two (see <see cref="TransportCode"/>).
    /// </summary>
    public static IReadOnlySet<TransportCode> RetryableStreamTransportCodes { get; } =
        new HashSet<TransportCode> { TransportCode.ECONNRESET, TransportCode.ETIMEDOUT };

    /// <summary>A transport-kind failure with a curated transport code.</summary>
    public static bool IsRetryableStreamTransportError(RetryErrorClassification classification) =>
        classification.Kind == Events.RetryErrorKind.Transport
        && RetryableStreamTransportCodes.Contains(classification.TransportCode);

    /// <summary>
    /// True when the provider traced a failure with its own request id but no HTTP status survived (a gateway error frame
    /// pushed into an already-200 stream). A separate predicate rather than a wider transport set: that set is socket-only.
    /// </summary>
    public static bool IsRetryableStatuslessUpstreamError(RetryErrorClassification classification) =>
        classification.Reason == "upstream-error-without-status";

    /// <summary>Tags a parked tool-call finish that the pipeline's error-path flush released.</summary>
    public static void MarkFlushedToolCallPark(GenerateContentResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        FlushedToolCallParks.TryAdd(response, new object());
    }

    public static bool IsFlushedToolCallPark(GenerateContentResponse response) =>
        response is not null && FlushedToolCallParks.TryGetValue(response, out _);
}
