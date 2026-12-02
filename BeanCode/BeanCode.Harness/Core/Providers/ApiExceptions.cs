namespace BeanCode.Harness.Core.Providers;

/// <summary>
/// Transport-level failure classes (<c>utils/retryErrorClassification.ts:503-517</c>); the <c>UND_ERR_*</c>
/// codes collapse to <c>ETIMEDOUT</c>/<c>ECONNRESET</c>.
/// </summary>
public enum TransportCode
{
    None,
    EAI_AGAIN,
    ECONNABORTED,
    ECONNREFUSED,
    ECONNRESET,
    EHOSTUNREACH,
    ENETUNREACH,
    ENOTFOUND,
    EPIPE,
    ETIMEDOUT,
}

/// <summary>
/// A provider/transport failure with the facts the retry and display code needs. The HTTP layer
/// (<c>Providers</c>) maps <c>HttpRequestException</c>, <c>IOException</c> and friends to this type, so
/// <c>Core</c> never references <c>System.Net.Http</c> (plan A-05).
/// </summary>
public class ApiException : Exception
{
    public ApiException(string message, int? status = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Status = status;
    }

    /// <summary>The HTTP status (100-599) when there is one.</summary>
    public int? Status { get; init; }

    /// <summary>The provider's request id (<c>x-request-id</c>), resolved while the response is still whole.</summary>
    public string? RequestId { get; init; }

    public string? ProviderCode { get; init; }

    public string? ProviderMessage { get; init; }

    /// <summary>The <c>Retry-After</c> / <c>retry-after-ms</c> hint.</summary>
    public TimeSpan? RetryAfter { get; init; }

    public TransportCode Transport { get; init; }
}

/// <summary><c>UnauthorizedError</c> (<c>utils/errors.ts:413-440</c>): always status 401; <c>Turn</c> rethrows it.</summary>
public sealed class UnauthorizedError(string message, Exception? innerException = null)
    : ApiException(message, 401, innerException);

/// <summary><c>ForbiddenError</c>: always status 403.</summary>
public sealed class ForbiddenError(string message, Exception? innerException = null)
    : ApiException(message, 403, innerException);

/// <summary><c>BadRequestError</c>: always status 400.</summary>
public sealed class BadRequestError(string message, Exception? innerException = null)
    : ApiException(message, 400, innerException);

/// <summary>
/// The HTTP 200 response to a streaming request had a content type incompatible with SSE (for example
/// <c>text/html</c> from a gateway block page); <c>NonSSEResponseError</c> of <c>pipeline.ts:437-460</c>.
/// <see cref="BodyPrefix"/> is bounded (the caller truncates it to 512 characters).
/// </summary>
public sealed class NonSseResponseError : ApiException
{
    public NonSseResponseError(string? contentType, int httpStatus, string bodyPrefix, string? requestId)
        : base(BuildMessage(contentType, httpStatus, bodyPrefix), httpStatus)
    {
        ContentType = contentType;
        HttpStatus = httpStatus;
        BodyPrefix = bodyPrefix;
        RequestId = requestId;
    }

    public string? ContentType { get; }

    public int HttpStatus { get; }

    public string BodyPrefix { get; }

    private static string BuildMessage(string? contentType, int httpStatus, string bodyPrefix)
    {
        var preview = bodyPrefix.Length > 0 ? $" Body prefix: {bodyPrefix}" : string.Empty;
        return $"Streaming request received a non-SSE response (HTTP {httpStatus}, Content-Type: "
            + $"{(string.IsNullOrEmpty(contentType) ? "unknown" : contentType)}).{preview}";
    }
}

/// <summary>
/// An error the provider embedded as stream content instead of a proper HTTP error (a chunk with
/// <c>finish_reason="error_finish"</c> and the message in <c>delta.content</c>); <c>StreamContentError</c> of
/// <c>pipeline.ts:296-304</c>.
/// </summary>
public sealed class StreamContentError(string message) : Exception(message);
