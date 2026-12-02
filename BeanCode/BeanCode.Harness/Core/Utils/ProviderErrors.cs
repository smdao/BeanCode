using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Core.Utils;

/// <summary>
/// One provider error body read out of an exception message (<c>getProviderErrorPayload</c>,
/// <c>utils/rateLimit.ts:235-320</c>): the SSE <c>data:</c> frames or the embedded JSON of a message such as
/// <c>{"error":{"code":"1302","message":"..."}}</c>.
/// </summary>
/// <param name="Code">The provider <c>code</c> (a string or a number, as text).</param>
/// <param name="SourceType">The <c>type</c> found directly on the error object.</param>
/// <param name="Type"><see cref="SourceType"/>, else the <c>type</c> of the JSON-encoded inner message.</param>
/// <param name="Message">The inner message when the provider JSON-encoded one, else the raw message.</param>
/// <param name="RequestId">A <c>request_id</c> / <c>requestId</c> field.</param>
public sealed record ProviderErrorPayload(string? Code, string? SourceType, string? Type, string? Message, string? RequestId);

/// <summary>
/// Reads and classifies the error bodies providers send (<c>utils/rateLimit.ts</c>, <c>quotaErrorDetection.ts</c>,
/// <c>contextLengthError.ts</c>, <c>request-payload-error.ts</c>, <c>errorParsing.ts</c>). JS error shapes become the typed
/// <see cref="ApiException"/> plus the JSON/SSE text of the message; every regex that sees provider text carries a
/// match timeout (trap T-05).
/// </summary>
public static partial class ProviderErrors
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private const int MaxJsonDepth = 32;

    /// <summary>Prefix of the friendly message of a permanent quota exhaustion (<c>QUOTA_EXHAUSTED_PREFIX</c>).</summary>
    public const string QuotaExhaustedPrefix = "Quota exhausted: ";

    private const string ApiErrorPrefix = "[API Error: ";

    private const string DefaultRateLimitSuffix =
        "\nPossible quota limitations in place or slow response times detected. Please wait and try again later.";

    // ---- message JSON -----------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>getJsonPayloads</c> + <c>getProviderErrorPayload</c>: the provider bodies embedded in <paramref name="message"/>
    /// (every SSE <c>data:</c> line, else the span from the first <c>{</c> to the last <c>}</c>).
    /// </summary>
    public static IReadOnlyList<ProviderErrorPayload> ReadProviderPayloads(string? message)
    {
        var result = new List<ProviderErrorPayload>();
        if (string.IsNullOrEmpty(message))
        {
            return result;
        }

        var parsedAny = false;
        foreach (var line in message.Split('\n'))
        {
            var text = line.TrimEnd('\r');
            if (!text.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = JsCompat.Trim(text["data:".Length..]);
            if (data.Length == 0 || data == "[DONE]")
            {
                continue;
            }

            if (TryParse(data) is { } element)
            {
                parsedAny = true;
                AddPayload(result, element);
            }
        }

        if (parsedAny)
        {
            return result;
        }

        var start = message.IndexOf('{', StringComparison.Ordinal);
        var end = message.LastIndexOf('}');
        if (start >= 0 && end > start && TryParse(message[start..(end + 1)]) is { } whole)
        {
            AddPayload(result, whole);
        }

        return result;
    }

    private static void AddPayload(List<ProviderErrorPayload> into, JsonElement payload)
    {
        if (ToPayload(payload) is { } p)
        {
            into.Add(p);
        }
    }

    private static ProviderErrorPayload? ToPayload(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var direct = payload;
        var source = payload.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : payload;

        var decoded = source.TryGetProperty("message", out var rawMessage) && rawMessage.ValueKind == JsonValueKind.String
            ? DecodeProviderMessage(rawMessage.GetString()!)
            : null;
        var code = ScalarText(source, "code") ?? (decoded is { } d1 ? ScalarText(d1, "code") : null);
        var sourceType = StringProp(source, "type");
        var type = sourceType ?? (decoded is { } d2 ? StringProp(d2, "type") : null);
        var message = decoded is { } d3 && StringProp(d3, "message") is { } inner
            ? inner
            : StringProp(source, "message");
        var requestId = StringProp(source, "request_id")
            ?? StringProp(source, "requestId")
            ?? StringProp(direct, "request_id")
            ?? StringProp(direct, "requestId")
            ?? (decoded is { } d4 ? StringProp(d4, "request_id") ?? StringProp(d4, "requestId") : null);

        return code is null && type is null && message is null && requestId is null
            ? null
            : new ProviderErrorPayload(code, sourceType, type, message, requestId);
    }

    /// <summary><c>decodeProviderMessage</c>: a message that is itself a JSON error object, flattened.</summary>
    private static JsonElement? DecodeProviderMessage(string message)
    {
        if (TryParse(message) is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        var source = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
        return StringProp(source, "message") is null ? null : source;
    }

    private static JsonElement? TryParse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            // Detach from the pooled document so the element outlives the `using`.
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? StringProp(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static string? ScalarText(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    /// <summary>
    /// The numeric <c>error.code</c> of a JSON body embedded in a message (<c>getErrorCode</c>'s ApiError arm):
    /// <c>{"error":{"code":429,"message":"..."}}</c> or the string form <c>"429"</c>; a non-numeric code is <c>null</c>.
    /// </summary>
    public static int? ReadEmbeddedNumericCode(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return null;
        }

        var start = message.IndexOf('{', StringComparison.Ordinal);
        if (start < 0 || TryParse(message[start..]) is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("message", out _))
        {
            return null;
        }

        return error.TryGetProperty("code", out var code) ? NumericCode(code) : null;
    }

    private static int? NumericCode(JsonElement code)
    {
        switch (code.ValueKind)
        {
            case JsonValueKind.Number when code.TryGetDouble(out var number):
                return number is > 0 and <= int.MaxValue && double.IsFinite(number) ? (int)number : null;
            case JsonValueKind.String:
                return NumericCode(code.GetString());
            default:
                return null;
        }
    }

    /// <summary><c>Number(code)</c> for a provider code string: plain decimal digits (optionally fractional), positive, finite.</summary>
    public static int? NumericCode(string? code)
    {
        if (code is null)
        {
            return null;
        }

        var trimmed = JsCompat.Trim(code);
        try
        {
            if (!DecimalNumber().IsMatch(trimmed))
            {
                return null;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) && value > 0 && value <= int.MaxValue
            ? (int)value
            : null;
    }

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex DecimalNumber();

    // ---- quota exhaustion -------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>isQuotaExhaustedError</c>: the message names a quota that is exhausted/exceeded AND carries a reset time —
    /// the combination that signals a permanent condition (retrying cannot succeed before the reset).
    /// </summary>
    public static bool IsQuotaExhaustedError(Exception? error)
    {
        var message = GetQuotaMessage(error);
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        var lower = message.ToLowerInvariant();
        return lower.Contains("quota", StringComparison.Ordinal)
            && (lower.Contains("exhausted", StringComparison.Ordinal) || lower.Contains("exceeded", StringComparison.Ordinal))
            && (lower.Contains("will reset", StringComparison.Ordinal) || lower.Contains("reset at", StringComparison.Ordinal));
    }

    /// <summary><c>formatQuotaExhaustedMessage</c>: the provider's wording plus an actionable hint, prefixed so it is surfaced verbatim.</summary>
    public static string FormatQuotaExhaustedMessage(Exception? error)
    {
        var raw = GetQuotaMessage(error) ?? string.Empty;
        if (raw.StartsWith(QuotaExhaustedPrefix, StringComparison.Ordinal))
        {
            return raw;
        }

        // Strip a leading "NNN " HTTP-status prefix so the text does not start with a bare status code.
        var stripped = LeadingStatus().Replace(raw, string.Empty, 1).Trim();
        if (stripped.Length == 0)
        {
            stripped = "quota has been exhausted";
        }

        return $"{QuotaExhaustedPrefix}{stripped}\n\nPlease retry after the reset time, or switch to another API key / auth method.";
    }

    [GeneratedRegex(@"^[0-9]{3}\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex LeadingStatus();

    private static string? GetQuotaMessage(Exception? error)
    {
        if (error is null)
        {
            return null;
        }

        var message = error.Message;
        // Unwrap a JSON error body so the nested human-readable message is surfaced instead of raw JSON.
        var start = message.IndexOf('{', StringComparison.Ordinal);
        if (start >= 0 && TryParse(message[start..]) is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("error", out var inner) && inner.ValueKind == JsonValueKind.Object
            && inner.TryGetProperty("message", out var innerMessage) && innerMessage.ValueKind == JsonValueKind.String)
        {
            return innerMessage.GetString();
        }

        return message;
    }

    // ---- context length / payload size ------------------------------------------------------------------------------

    private static readonly Regex[] TimeoutPatterns =
    [
        Rx(@"\bcontext deadline exceeded\b"),
        Rx(@"\bdeadline exceeded\b"),
        Rx(@"\b(?:request|connection|read|context)\s+timed out\b"),
        Rx(@"\b(?:request|connection|read|context)\s+timeout\b"),
        Rx(@"\b(?:timeout|timed out)\s+(?:after|while|during)\b"),
    ];

    private static readonly Regex[] ContextLengthPatterns =
    [
        Rx(@"\bcontext[_\s-]?length[_\s-]?exceeded\b"),
        Rx(@"\bmaximum context length\b"),
        Rx(@"\bprompt\s+(?:is\s+)?too long\b"),
        Rx(@"\binput\s+(?:token\s+)?(?:count\s+|length\s+)?(?:is\s+)?too long\b"),
        Rx(@"\brange of input length should be\b"),
        Rx(@"\binputs`?\s+tokens\s*\+\s*`?max_new_tokens`?\s+must be\s*<="),
        Rx(@"\binputs`?\s+must have less than\s+\d[\d,]*\s+tokens\b"),
        Rx(@"\btoo many tokens\b"),
        Rx(@"\btokens?\s*>\s*[\d,]+\s*(?:maximum|max|limit)\b"),
        Rx(@"\b(?:input|prompt|messages?|context)\b[^\n]{0,120}\btokens?\b[^\n]{0,120}\bexceed(?:s|ed|ing)?\b"),
        Rx(@"\bexceeds the available context size\b"),
    ];

    private static readonly Regex[] PayloadTooLargePatterns =
    [
        Rx(@"\brequest entity too large\b"),
        Rx(@"\brequest (?:body|payload|size)\s+(?:is\s+)?too large\b"),
        Rx(@"\bpayload too large\b"),
        Rx(@"\bcontent too large\b"),
    ];

    private static Regex Rx(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ECMAScript, RegexTimeout);

    /// <summary>
    /// <c>getContextLengthExceededInfo(...).isExceeded</c>: some fragment of the error (message, provider message, cause
    /// chain) names a context-length failure and is not itself a timeout message. The token-count parsing that feeds
    /// reactive compression is not ported (S-40).
    /// </summary>
    public static bool IsContextLengthExceeded(Exception? error)
    {
        foreach (var fragment in Fragments(error))
        {
            if (Any(TimeoutPatterns, fragment))
            {
                continue;
            }

            if (Any(ContextLengthPatterns, fragment))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>getRequestPayloadTooLargeInfo(...).isTooLarge</c>: HTTP 413 anywhere on the cause chain, or the usual wording.</summary>
    public static bool IsRequestPayloadTooLarge(Exception? error)
    {
        if (error is null)
        {
            return false;
        }

        var depth = 0;
        for (var current = error; current is not null && depth < 5; current = current.InnerException, depth++)
        {
            if (ErrorUtils.GetErrorStatus(current) == 413)
            {
                return true;
            }
        }

        return Any(PayloadTooLargePatterns, error.Message);
    }

    private static bool Any(Regex[] patterns, string text)
    {
        foreach (var pattern in patterns)
        {
            try
            {
                if (pattern.IsMatch(text))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // a pathological message is treated as "no match"
            }
        }

        return false;
    }

    private static IEnumerable<string> Fragments(Exception? error)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var depth = 0;
        for (var current = error; current is not null && depth <= 4; current = current.InnerException, depth++)
        {
            foreach (var text in new[] { current.Message, (current as ApiException)?.ProviderMessage })
            {
                var trimmed = text?.Trim();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                {
                    yield return trimmed;
                }
            }
        }
    }

    /// <summary><c>isSchemaDepthError</c> (<c>llm-chat.ts:8214</c>).</summary>
    public static bool IsSchemaDepthError(string errorMessage) =>
        errorMessage.Contains("maximum schema depth exceeded", StringComparison.Ordinal);

    /// <summary><c>isInvalidArgumentError</c> (<c>llm-chat.ts:8218</c>).</summary>
    public static bool IsInvalidArgumentError(string errorMessage) =>
        errorMessage.Contains("Request contains an invalid argument", StringComparison.Ordinal);

    // ---- display ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>parseAndFormatApiError</c>, string arm (<c>utils/errorParsing.ts</c>): <c>[API Error: ...]</c> around the
    /// message (the inner message of an embedded <c>{"error":{...}}</c> body when there is one), idempotent on an already
    /// formatted message, with the default rate-limit hint when the embedded code is numeric 429.
    /// </summary>
    public static string ParseAndFormatApiError(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (IsAlreadyFormatted(message))
        {
            return message;
        }

        var jsonStart = message.IndexOf('{', StringComparison.Ordinal);
        if (jsonStart < 0)
        {
            return $"{ApiErrorPrefix}{message}]";
        }

        if (TryParse(message[jsonStart..]) is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("message", out var rawMessage))
        {
            var finalMessage = rawMessage.ValueKind == JsonValueKind.String ? rawMessage.GetString()! : rawMessage.GetRawText();
            if (TryParse(finalMessage) is { ValueKind: JsonValueKind.Object } nestedRoot
                && nestedRoot.TryGetProperty("error", out var nestedError) && nestedError.ValueKind == JsonValueKind.Object
                && nestedError.TryGetProperty("message", out var nestedMessage))
            {
                finalMessage = nestedMessage.ValueKind == JsonValueKind.String ? nestedMessage.GetString()! : nestedMessage.GetRawText();
            }

            var statusText = error.TryGetProperty("status", out var status) && IsTruthy(status) ? $" (Status: {ScalarString(status)})" : string.Empty;
            var text = $"{ApiErrorPrefix}{finalMessage}{statusText}]";
            if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var numeric) && numeric == 429)
            {
                text += DefaultRateLimitSuffix;
            }

            return text;
        }

        return $"{ApiErrorPrefix}{message}]";
    }

    private static bool IsTruthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() is { Length: > 0 },
        JsonValueKind.Number => value.TryGetDouble(out var number) && number != 0,
        JsonValueKind.True => true,
        JsonValueKind.Object or JsonValueKind.Array => true,
        _ => false,
    };

    private static string ScalarString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    private static bool IsAlreadyFormatted(string value)
    {
        var trimmed = value.TrimEnd();
        if (trimmed.StartsWith(QuotaExhaustedPrefix, StringComparison.Ordinal))
        {
            return true;
        }

        if (!trimmed.StartsWith(ApiErrorPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        return trimmed.EndsWith(']') || trimmed.Contains("]" + DefaultRateLimitSuffix, StringComparison.Ordinal);
    }
}
