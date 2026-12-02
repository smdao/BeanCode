using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Providers;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Chat;

/// <summary>Whether a classified failure is worth retrying (<c>RetryErrorDiagnosis</c>).</summary>
public enum RetryErrorDiagnosis
{
    Retryable,
    FailFast,
    Unknown,
}

/// <summary>The context a failure is classified in (<c>RetryErrorClassificationContext</c>); auth types are not ported (S-24).</summary>
public sealed record RetryErrorClassificationContext
{
    public IReadOnlyList<int>? ExtraRetryErrorCodes { get; init; }
}

/// <summary>The verdict of <see cref="RetryErrorClassifier.Classify"/> (<c>RetryErrorClassification</c>).</summary>
public sealed record RetryErrorClassification
{
    public required RetryErrorKind Kind { get; init; }

    public required RetryErrorDiagnosis Diagnosis { get; init; }

    /// <summary>A fixed identifier from <see cref="RetryErrorClassifier.DiagnosticReasons"/>.</summary>
    public required string Reason { get; init; }

    public int? StatusCode { get; init; }

    public string? ProviderCode { get; init; }

    public string? ProviderMessage { get; init; }

    public string? RequestId { get; init; }

    public TransportCode TransportCode { get; init; }
}

/// <summary>
/// Classifies retry-related failures (<c>utils/retryErrorClassification.ts</c>): labels the observed error shape and
/// drives control through <see cref="IsRetryableUpstreamError"/> and the stream predicates of
/// <see cref="StreamTransportRetry"/>.
/// </summary>
/// <remarks>
/// Upstream sniffs JS error shapes (<c>status</c>, <c>code</c>, <c>cause.code</c>, <c>requestID</c>); here the facts come from
/// the typed <see cref="ApiException"/> (status, provider code/message, request id, <see cref="TransportCode"/>) that the
/// Providers layer builds, plus the JSON/SSE text of the message for errors that arrive as stream content.
/// Classification table (first match wins):
/// <list type="bullet">
/// <item><description><c>OperationCanceledException</c> → abort / fail-fast.</description></item>
/// <item><description>allocated-quota provider code → provider-business / fail-fast.</description></item>
/// <item><description>rate-limit error (429, 503, 1302, 1305, extras, throttle body) → retryable.</description></item>
/// <item><description>transport code and status absent or 5xx → transport / retryable.</description></item>
/// <item><description>status 529 → retryable; 401/403 → fail-fast; other 4xx → fail-fast unless a wrapped network failure or an empty body; 5xx → retryable; else unknown.</description></item>
/// <item><description>no status: permanent provider code → fail-fast; a provider request id → retryable (<c>upstream-error-without-status</c>); else unknown.</description></item>
/// </list>
/// </remarks>
public static partial class RetryErrorClassifier
{
    private const int MaxCauseDepth = 4;

    /// <summary>Every <c>reason</c> literal this classifier can produce (<c>RETRY_DIAGNOSTIC_REASONS</c>); the display projection fails closed on anything else.</summary>
    public static IReadOnlySet<string> DiagnosticReasons { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "aborted",
        "allocated-quota-exceeded",
        "auth-error",
        "capacity-overload",
        "client-error",
        "empty-body-4xx",
        "http-status",
        "network-error",
        "permanent-provider-code",
        "rate-limit",
        "server-error",
        "transport-error",
        "unclassified",
        "upstream-error-without-status",
    };

    public static RetryErrorClassification Classify(Exception? error, RetryErrorClassificationContext? context = null)
    {
        if (error is null || IsAbort(error))
        {
            return new RetryErrorClassification { Kind = RetryErrorKind.Abort, Diagnosis = RetryErrorDiagnosis.FailFast, Reason = "aborted" };
        }

        context ??= new RetryErrorClassificationContext();
        var details = RateLimit.GetRateLimitErrorDetails(error);
        var statusCode = details.StatusCode;
        var api = error as ApiException;
        var providerCode = details.ProviderCode ?? api?.ProviderCode;
        var providerMessage = details.ProviderMessage ?? api?.ProviderMessage;
        // An empty string is not an identifier: a header that is present but empty falls through like an absent one.
        var requestId = string.IsNullOrEmpty(details.RequestId) ? NonEmpty(api?.RequestId) : details.RequestId;

        RetryErrorClassification Result(RetryErrorKind kind, RetryErrorDiagnosis diagnosis, string reason, TransportCode transport = TransportCode.None) =>
            new()
            {
                Kind = kind,
                Diagnosis = diagnosis,
                Reason = reason,
                StatusCode = statusCode,
                ProviderCode = providerCode,
                ProviderMessage = providerMessage,
                RequestId = requestId,
                TransportCode = transport,
            };

        if (providerCode == "Throttling.AllocationQuota")
        {
            return Result(RetryErrorKind.ProviderBusiness, RetryErrorDiagnosis.FailFast, "allocated-quota-exceeded");
        }

        if (RateLimit.IsRateLimitError(error, context.ExtraRetryErrorCodes))
        {
            var kind = details.Transport == "sse"
                ? RetryErrorKind.SseProvider
                : statusCode is not null ? RetryErrorKind.Http : RetryErrorKind.Provider;
            return Result(kind, RetryErrorDiagnosis.Retryable, "rate-limit");
        }

        // Transport-level codes win over a transient (5xx) or absent status; a definitive 4xx stays authoritative.
        var transportCode = GetTransportCode(error);
        if (transportCode != TransportCode.None && (statusCode is null || statusCode >= 500))
        {
            return Result(RetryErrorKind.Transport, RetryErrorDiagnosis.Retryable, "transport-error", transportCode);
        }

        if (statusCode is { } status)
        {
            var kind = details.Transport == "sse" ? RetryErrorKind.SseProvider : RetryErrorKind.Http;

            if (status == 529)
            {
                return Result(kind, RetryErrorDiagnosis.Retryable, "capacity-overload");
            }

            if (status is 401 or 403)
            {
                return Result(kind, RetryErrorDiagnosis.FailFast, "auth-error");
            }

            if (status is >= 400 and < 500)
            {
                // A 4xx that is really a wrapped low-level network failure ("network error for request ...") is transient.
                // TransportCode stays unset on purpose: it would admit these into the transport-keyed replay/continuation gates.
                if (providerCode is null && providerMessage is null && HasNetworkFailureCause(error))
                {
                    return Result(RetryErrorKind.Transport, RetryErrorDiagnosis.Retryable, "network-error");
                }

                // A bodyless 4xx ("<status> status code (no body)") has no provider code/type/message to act on; it is
                // transient and spurious, so the bounded retry applies. Same reason for leaving TransportCode unset.
                if (providerCode is null
                    && (providerMessage is null || EmptyBodyMessage().IsMatchSafe(providerMessage))
                    && IsEmptyBodyError(error))
                {
                    return Result(kind, RetryErrorDiagnosis.Retryable, "empty-body-4xx");
                }

                return Result(kind, RetryErrorDiagnosis.FailFast, "client-error");
            }

            if (status is >= 500 and < 600)
            {
                return Result(kind, RetryErrorDiagnosis.Retryable, "server-error");
            }

            return Result(kind, RetryErrorDiagnosis.Unknown, "http-status");
        }

        // With no status left to read, permanence has to come off the provider body: a moderation rejection necessarily
        // arrives after the 200, and re-sending the identical request can never succeed.
        var statuslessKind = details.Transport == "sse" ? RetryErrorKind.SseProvider : RetryErrorKind.Provider;
        if (IsPermanentProviderCode(providerCode) || IsPermanentProviderCode(details.ProviderType))
        {
            return Result(statuslessKind, RetryErrorDiagnosis.FailFast, "permanent-provider-code");
        }

        // An upstream error body that carries the provider's own request id but no HTTP status (a gateway error frame pushed
        // into an already-200 stream). Only a request id opens this gate; local failures carry none and stay unclassified.
        if (requestId is not null)
        {
            return Result(statuslessKind, RetryErrorDiagnosis.Retryable, "upstream-error-without-status");
        }

        return Result(RetryErrorKind.Unknown, RetryErrorDiagnosis.Unknown, "unclassified");
    }

    /// <summary><c>toRetryDiagnostics</c>: the allowlisted display projection of a classification.</summary>
    public static RetryDiagnostics ToRetryDiagnostics(RetryErrorClassification classification)
    {
        ArgumentNullException.ThrowIfNull(classification);
        var reason = DiagnosticReasons.Contains(classification.Reason) ? classification.Reason : "unclassified";
        var statusCode = classification.StatusCode is >= 100 and <= 599 ? classification.StatusCode : null;
        return new RetryDiagnostics
        {
            Kind = classification.Kind,
            Reason = reason,
            TransportCode = classification.TransportCode == TransportCode.None ? null : classification.TransportCode.ToString(),
            StatusCode = statusCode,
        };
    }

    /// <summary>
    /// <c>isRetryableUpstreamError</c>: the retry verdict for everything an HTTP status of its own does not decide —
    /// rate limits, transport failures, 5xx/529 and status-less upstream bodies with a request id.
    /// </summary>
    public static bool IsRetryableUpstreamError(Exception? error, IReadOnlyList<int>? extraRetryErrorCodes = null) =>
        RateLimit.IsRateLimitError(error, extraRetryErrorCodes)
        || Classify(error, new RetryErrorClassificationContext { ExtraRetryErrorCodes = extraRetryErrorCodes }).Diagnosis == RetryErrorDiagnosis.Retryable;

    private static readonly HashSet<int> FallbackEligibleStatusCodes = [429, 503, 529];

    /// <summary><c>isFallbackEligible</c>: capacity statuses only, after same-model retries; the fallback chain itself is not ported (S-42).</summary>
    public static bool IsFallbackEligible(RetryErrorClassification classification) =>
        classification.Kind != RetryErrorKind.Transport
        && classification.StatusCode is { } status
        && FallbackEligibleStatusCodes.Contains(status)
        && classification.Diagnosis is not (RetryErrorDiagnosis.FailFast or RetryErrorDiagnosis.Unknown);

    /// <summary>The transport code on the error or, within four levels, on its causes.</summary>
    public static TransportCode GetTransportCode(Exception? error)
    {
        var depth = 0;
        for (var current = error; current is not null && depth <= MaxCauseDepth; current = current.InnerException, depth++)
        {
            if (current is ApiException { Transport: not TransportCode.None } api)
            {
                return api.Transport;
            }
        }

        return TransportCode.None;
    }

    /// <summary>A 4xx wrapper around a low-level network failure, detected by the message marker down the cause chain.</summary>
    public static bool HasNetworkFailureCause(Exception? error) => AnyMessageMatches(error, NetworkFailureMessage());

    /// <summary>The marker of a 4xx whose provider body was empty (<c>status code (no body)</c>), down the cause chain.</summary>
    public static bool IsEmptyBodyError(Exception? error) => AnyMessageMatches(error, EmptyBodyMessage());

    private static bool AnyMessageMatches(Exception? error, Regex pattern)
    {
        var depth = 0;
        for (var current = error; current is not null && depth <= MaxCauseDepth; current = current.InnerException, depth++)
        {
            if (pattern.IsMatchSafe(current.Message))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"network error for request ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex NetworkFailureMessage();

    [GeneratedRegex(@"status code \(no body\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex EmptyBodyMessage();

    // Provider codes meaning "re-sending this exact request can never succeed": content moderation, credentials/billing, a
    // malformed request, and a payload refused for its size. Separators are optional and case is ignored because one
    // rejection reaches this classifier in several spellings.
    [GeneratedRegex(
        @"^(?:response[_-]?data[_-]?inspection[_-]?failed|data[_-]?inspection[_-]?failed|content[_-]?filter|invalid[_-]?api[_-]?key|arrearage|insufficient[_-]?quota|model[._-]?access[_-]?denied|invalid[_-]?request[_-]?error|authentication[_-]?error|permission[_-]?error|not[_-]?found[_-]?error|billing[_-]?error|invalid[_-]?parameter(?:[_-]?error)?|context[_-]?length[_-]?exceeded|request[_-]?too[_-]?large)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex PermanentProviderCode();

    private static bool IsPermanentProviderCode(string? providerCode) =>
        providerCode is not null && PermanentProviderCode().IsMatchSafe(providerCode);

    private static bool IsAbort(Exception error) =>
        error is OperationCanceledException || (error is AggregateException { InnerExceptions.Count: 1 } aggregate && IsAbort(aggregate.InnerExceptions[0]));

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static bool IsMatchSafe(this Regex pattern, string text)
    {
        try
        {
            return pattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
