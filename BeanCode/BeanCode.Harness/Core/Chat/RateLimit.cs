using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Providers;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Chat;

/// <summary>Structured diagnostic fields of a rate-limit error (<c>RateLimitErrorDetails</c>, <c>utils/rateLimit.ts:31-47</c>).</summary>
public sealed record RateLimitErrorDetails
{
    public int? StatusCode { get; init; }

    public string? ProviderCode { get; init; }

    public string? ProviderType { get; init; }

    public string? ProviderMessage { get; init; }

    public string? RequestId { get; init; }

    /// <summary><c>http</c>, <c>sse</c> (raw SSE framing survived into the message) or <c>unknown</c>.</summary>
    public required string Transport { get; init; }
}

/// <summary>Rate-limit / throttling detection (<c>utils/rateLimit.ts</c>), over typed exceptions and message JSON.</summary>
public static partial class RateLimit
{
    /// <summary>
    /// Known rate-limit codes across providers: 429 (HTTP Too Many Requests), 503 (provider overload), 1302 (Z.AI GLM),
    /// 1305 (DashScope internal rate limit) (<c>rateLimit.ts:16</c>).
    /// </summary>
    public static IReadOnlySet<int> ErrorCodes { get; } = new HashSet<int> { 429, 503, 1302, 1305 };

    /// <summary>
    /// <c>isRateLimitError</c>: the error's code (provider code, embedded JSON code, then HTTP status) is a known
    /// rate-limit code or one of <paramref name="extraCodes"/>; an error without any code is checked for a
    /// status-less throttle body.
    /// </summary>
    public static bool IsRateLimitError(Exception? error, IReadOnlyList<int>? extraCodes = null)
    {
        if (error is null)
        {
            return false;
        }

        var code = GetErrorCode(error);
        if (code is null)
        {
            return IsStatuslessThrottle(error);
        }

        if (ErrorCodes.Contains(code.Value))
        {
            return true;
        }

        return extraCodes is not null && extraCodes.Contains(code.Value);
    }

    /// <summary>
    /// <c>getErrorCode</c>: a numeric provider code, else the code of a JSON body embedded in the message, else the HTTP
    /// status (including the <c>HTTP_STATUS/NNN</c> SSE marker).
    /// </summary>
    public static int? GetErrorCode(Exception error)
    {
        if (error is ApiException { ProviderCode: { } providerCode } && ProviderErrors.NumericCode(providerCode) is { } numericProviderCode)
        {
            return numericProviderCode;
        }

        if (ProviderErrors.ReadEmbeddedNumericCode(error.Message) is { } embedded)
        {
            return embedded;
        }

        return ErrorUtils.GetErrorStatus(error);
    }

    private static bool IsStatuslessThrottle(Exception error)
    {
        if (error is ApiException { ProviderCode: "rate_limit_error" or "overloaded_error" })
        {
            return true;
        }

        foreach (var payload in ProviderErrors.ReadProviderPayloads(error.Message))
        {
            var type = payload.SourceType;
            if (type is "rate_limit_error" or "overloaded_error")
            {
                return true;
            }

            if (type != "invalid_request_error" || payload.Message is null)
            {
                continue;
            }

            // Some gateways put a temporary throttle inside invalid_request_error, with another JSON-encoded message
            // instead of a numeric status.
            var detail = payload.Message;
            try
            {
                if (TooManyRequests().IsMatch(JsCompat.Trim(detail)) && WaitOrTryAgain().IsMatch(detail))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // a hostile message is not a throttle
            }
        }

        return false;
    }

    [GeneratedRegex(@"^too many requests\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ECMAScript, matchTimeoutMilliseconds: 250)]
    private static partial Regex TooManyRequests();

    [GeneratedRegex(@"\b(?:wait|try(?:ing)? again)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ECMAScript, matchTimeoutMilliseconds: 250)]
    private static partial Regex WaitOrTryAgain();

    /// <summary><c>getRateLimitErrorDetails</c>: diagnostic fields without changing retryability decisions.</summary>
    public static RateLimitErrorDetails GetRateLimitErrorDetails(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var statusCode = ErrorUtils.GetErrorStatus(error);
        var payload = ProviderErrors.ReadProviderPayloads(error.Message).FirstOrDefault();
        var message = error.Message;
        var transport = message.Contains("event:error", StringComparison.Ordinal) || message.Contains("HTTP_STATUS/", StringComparison.Ordinal)
            ? "sse"
            : statusCode is not null ? "http" : "unknown";

        var api = error as ApiException;
        var providerCode = payload?.Code is not null || payload?.Type is not null
            ? payload.Code ?? payload.Type
            : api?.ProviderCode;
        return new RateLimitErrorDetails
        {
            StatusCode = statusCode,
            ProviderCode = providerCode,
            ProviderType = payload?.Type,
            ProviderMessage = payload?.Message ?? api?.ProviderMessage,
            RequestId = payload?.RequestId ?? api?.RequestId,
            Transport = transport,
        };
    }
}
