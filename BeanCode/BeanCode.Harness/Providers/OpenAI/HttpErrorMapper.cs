using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// Maps HTTP failures to Core exceptions (plan D-26, T-10, T-13): the message building of upstream's
/// <c>errorHandler.ts</c>, the transport classes of <c>retryErrorClassification.ts</c> and the <c>Retry-After</c> parsing
/// of <c>retryPolicy.ts:88-118</c>, rewritten on .NET types. Core never references <c>System.Net.Http</c>, so this is where
/// <see cref="HttpRequestException"/>, <see cref="SocketException"/> and <see cref="IOException"/> become
/// <see cref="ApiException"/> with a <see cref="TransportCode"/>.
/// </summary>
/// <remarks>
/// Invariants: a caller's cancellation is never reported as a timeout; nothing in a message contains the API key or an
/// <c>Authorization</c> value (every message goes through <see cref="SecretRedactor"/>).
/// </remarks>
public static class HttpErrorMapper
{
    /// <summary>Largest error body read (bytes); the rest is ignored.</summary>
    public const int MaxErrorBodyBytes = 64 * 1024;

    private const int MaxMessageBodyChars = 500;

    private const double MaxTimeoutMs = 2_147_483_647;

    private static readonly Regex DecimalSeconds = new("^[0-9]+(\\.[0-9]+)?$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// Builds the exception for a non-success response: <see cref="UnauthorizedError"/> (401), <see cref="ForbiddenError"/>
    /// (403), <see cref="BadRequestError"/> (400) or a plain <see cref="ApiException"/>, carrying the status, the provider's
    /// <c>error.code</c>/<c>type</c>/<c>message</c>, the request id and the <c>Retry-After</c> hint.
    /// </summary>
    public static async Task<ApiException> FromResponseAsync(
        HttpResponseMessage response,
        SecretRedactor redactor,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);

        var status = (int)response.StatusCode;
        var body = await ReadBoundedTextAsync(response, MaxErrorBodyBytes, cancellationToken).ConfigureAwait(false);

        string? providerMessage = null;
        string? providerCode = null;
        if (SafeJson.TryParse(body, out var parsed) && parsed is JsonObject root)
        {
            // `{ "error": { message, code, type } }`; some gateways put the fields at the root.
            var error = root["error"] as JsonObject ?? root;
            providerMessage = WireJson.Text(error["message"]);
            providerCode = ScalarText(error["code"]) ?? ScalarText(error["type"]);
            if (providerMessage is null && root["error"] is JsonValue plain)
            {
                providerMessage = WireJson.Text(plain);
            }
        }

        string detail;
        if (!string.IsNullOrWhiteSpace(providerMessage))
        {
            detail = providerMessage;
        }
        else if (body.Trim().Length > 0)
        {
            detail = Truncate(body.Trim(), MaxMessageBodyChars);
        }
        else
        {
            detail = "status code (no body)";
        }

        var message = redactor.Redact($"{status} {Sanitize(detail)}");
        var requestId = RequestIdOf(response);
        var retryAfter = ParseRetryAfter(response, timeProvider.GetUtcNow());
        var redactedProviderMessage = providerMessage is null ? null : redactor.Redact(Sanitize(providerMessage));
        providerCode = providerCode is null ? null : redactor.Redact(Sanitize(providerCode));

        return status switch
        {
            401 => new UnauthorizedError(message) { RequestId = requestId, ProviderCode = providerCode, ProviderMessage = redactedProviderMessage, RetryAfter = retryAfter },
            403 => new ForbiddenError(message) { RequestId = requestId, ProviderCode = providerCode, ProviderMessage = redactedProviderMessage, RetryAfter = retryAfter },
            400 => new BadRequestError(message) { RequestId = requestId, ProviderCode = providerCode, ProviderMessage = redactedProviderMessage, RetryAfter = retryAfter },
            _ => new ApiException(message, status) { RequestId = requestId, ProviderCode = providerCode, ProviderMessage = redactedProviderMessage, RetryAfter = retryAfter },
        };
    }

    // TODO(port): S-13 EnhancedErrorHandler's subscription branches (quota display, session-expired message) and structured diagnostics logging — skipped because subscription auth and telemetry are not ported
    /// <summary>
    /// Maps an exception raised while sending a request or reading its body. A caller cancellation comes back unchanged
    /// (an <see cref="OperationCanceledException"/>), never as a timeout; a request-timeout expiry and
    /// <see cref="TimeoutException"/> become <see cref="TransportCode.ETIMEDOUT"/>; socket and I/O failures get their
    /// transport class; <see cref="ApiException"/>s pass through; anything else is returned unchanged.
    /// </summary>
    /// <param name="error">The failure.</param>
    /// <param name="callerToken">The token the caller passed in.</param>
    /// <param name="requestTimedOut">Whether this request's own timeout (connect + first response) fired.</param>
    /// <param name="requestTimeout">That timeout, for the message.</param>
    public static Exception FromException(
        Exception error,
        CancellationToken callerToken,
        bool requestTimedOut,
        TimeSpan requestTimeout,
        SecretRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(error);

        if (error is ApiException)
        {
            return error;
        }

        if (error is OperationCanceledException)
        {
            if (callerToken.IsCancellationRequested)
            {
                return error;
            }

            if (requestTimedOut || HasInner<TimeoutException>(error))
            {
                return RequestTimeoutError(requestTimeout, redactor, error);
            }

            return new ApiException("The request was aborted before it completed.", innerException: CleanInner(error, redactor))
            {
                Transport = TransportCode.ECONNABORTED,
            };
        }

        if (error is TimeoutException)
        {
            return RequestTimeoutError(requestTimeout, redactor, error);
        }

        var socket = FindInner<SocketException>(error);
        if (socket is not null && TransportFromSocketError(socket.SocketErrorCode) is var fromSocket and not TransportCode.None)
        {
            return new ApiException(redactor.Redact(Sanitize(FirstLine(error.Message))), StatusOf(error), CleanInner(error, redactor))
            {
                Transport = fromSocket,
            };
        }

        if (error is HttpRequestException http)
        {
            var transport = http.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => TransportCode.ENOTFOUND,
                HttpRequestError.ConnectionError => TransportCode.ECONNREFUSED,
                HttpRequestError.ResponseEnded => TransportCode.ECONNRESET,
                _ => TransportCode.None,
            };
            return new ApiException(redactor.Redact(Sanitize(FirstLine(http.Message))), StatusOf(http), CleanInner(http, redactor)) { Transport = transport };
        }

        if (error is IOException and not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException or DriveNotFoundException))
        {
            // A connection that drops mid-stream surfaces as an IOException (often wrapping a SocketException).
            return new ApiException(redactor.Redact(Sanitize(FirstLine(error.Message))), null, CleanInner(error, redactor)) { Transport = TransportCode.ECONNRESET };
        }

        return error;
    }

    private static ApiException RequestTimeoutError(TimeSpan timeout, SecretRedactor redactor, Exception inner)
    {
        var seconds = Math.Max(0, (int)Math.Round(timeout.TotalSeconds));
        var message =
            $"Request timeout after {seconds}s. Try reducing input length or increasing timeout in config."
            + "\n\nTroubleshooting tips:\n- Reduce input length or complexity"
            + "\n- Increase timeout in config: OpenAiGeneratorOptions.RequestTimeout"
            + "\n- Check network connectivity";
        return new ApiException(redactor.Redact(message), null, CleanInner(inner, redactor)) { Transport = TransportCode.ETIMEDOUT };
    }

    // The original exception is kept as the inner exception for diagnostics only when no message in its chain contains a
    // secret: ToString() of the mapped error prints the whole chain (plan A-14).
    private static Exception? CleanInner(Exception error, SecretRedactor redactor)
    {
        var current = error;
        for (var depth = 0; current is not null && depth < 8; depth++, current = current.InnerException)
        {
            if (redactor.Redact(current.Message) != current.Message)
            {
                return null;
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(e => CleanInner(e, redactor) is null))
            {
                return null;
            }
        }

        return error;
    }

    /// <summary>Socket error → transport class (the <c>UND_ERR_*</c> codes collapse to <c>ETIMEDOUT</c>/<c>ECONNRESET</c>).</summary>
    public static TransportCode TransportFromSocketError(SocketError error) => error switch
    {
        SocketError.ConnectionRefused => TransportCode.ECONNREFUSED,
        SocketError.HostNotFound or SocketError.NoData => TransportCode.ENOTFOUND,
        SocketError.TryAgain => TransportCode.EAI_AGAIN,
        SocketError.HostUnreachable or SocketError.HostDown => TransportCode.EHOSTUNREACH,
        SocketError.NetworkUnreachable or SocketError.NetworkDown => TransportCode.ENETUNREACH,
        SocketError.ConnectionReset => TransportCode.ECONNRESET,
        SocketError.ConnectionAborted => TransportCode.ECONNABORTED,
        SocketError.TimedOut => TransportCode.ETIMEDOUT,
        SocketError.Shutdown => TransportCode.EPIPE,
        _ => TransportCode.None,
    };

    /// <summary>
    /// The retry wait the server asked for: <c>retry-after-ms</c> (decimal milliseconds), else <c>Retry-After</c> as decimal
    /// seconds or an HTTP date, capped at 2^31-1 ms (<c>getRetryAfterDelayMs</c>); <c>null</c> when absent or unparsable.
    /// </summary>
    public static TimeSpan? ParseRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var millis = FirstHeader(response, "retry-after-ms");
        if (millis is not null && IsDecimal(millis.Trim()) && double.TryParse(millis.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && double.IsFinite(ms))
        {
            return TimeSpan.FromMilliseconds(Math.Min(ms, MaxTimeoutMs));
        }

        var value = FirstHeader(response, "retry-after");
        if (value is null)
        {
            return null;
        }

        var trimmed = value.Trim();

        // RFC 7231 delay-seconds is decimal digits only (optionally fractional here, as upstream): "0x10" or "1e3" must
        // not silently become a wrong delay, so they fall through to the HTTP-date branch.
        if (IsDecimal(trimmed) && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds >= 0)
        {
            return TimeSpan.FromMilliseconds(Math.Min(seconds * 1000, MaxTimeoutMs));
        }

        if (!DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var retryAt))
        {
            return null;
        }

        var delayMs = (retryAt - now).TotalMilliseconds;
        return delayMs > 0 ? TimeSpan.FromMilliseconds(Math.Min(delayMs, MaxTimeoutMs)) : TimeSpan.Zero;
    }

    /// <summary>The provider's request id: <c>x-request-id</c>, else <c>request-id</c>.</summary>
    public static string? RequestIdOf(HttpResponseMessage response) =>
        FirstHeader(response, "x-request-id") ?? FirstHeader(response, "request-id");

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> of the body as UTF-8 text; a failure while reading yields what was read
    /// (an error body is best-effort diagnostics).
    /// </summary>
    public static async Task<string> ReadBoundedTextAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[maxBytes];
            var total = 0;
            while (total < maxBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (Exception e) when (e is IOException or HttpRequestException or ObjectDisposedException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    internal static string Sanitize(string text)
    {
        // Control characters (terminal escape sequences from a hostile body) never reach a message.
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            builder.Append(c < 0x20 && c is not ('\n' or '\t') || c == 0x7F ? ' ' : c);
        }

        return builder.ToString();
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "...";

    private static string FirstLine(string text)
    {
        var index = text.IndexOfAny(['\r', '\n']);
        return index < 0 ? text : text[..index];
    }

    private static string? ScalarText(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text.Length > 0 ? text : null,
        JsonValue value => value.ToJsonString(),
        _ => null,
    };

    private static bool IsDecimal(string text)
    {
        try
        {
            return DecimalSeconds.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string? FirstHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static int? StatusOf(Exception error) => error is HttpRequestException { StatusCode: { } code } ? (int)code : null;

    private static bool HasInner<T>(Exception error)
        where T : Exception => FindInner<T>(error) is not null;

    private static T? FindInner<T>(Exception error)
        where T : Exception
    {
        var current = error;
        for (var depth = 0; current is not null && depth < 6; depth++, current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (FindInner<T>(inner) is { } found)
                    {
                        return found;
                    }
                }
            }
        }

        return null;
    }
}
