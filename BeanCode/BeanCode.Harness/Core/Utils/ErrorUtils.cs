using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Core.Utils;

/// <summary>Error inspection helpers (<c>utils/errors.ts</c>, <c>utils/errorParsing.ts</c>).</summary>
public static class ErrorUtils
{
    private const int MaxStringifiedErrorMessageLength = 1000;
    private const int MaxRequestIdCauseDepth = 4;
    private const int MaxRequestIdLength = 128;

    // JS semantics: ASCII digits and word boundary (RegexOptions.ECMAScript), with a timeout since the text
    // comes from a provider (trap T-05).
    private static readonly Regex HttpStatusMarker = new(
        @"HTTP_STATUS/([0-9]{3})\b",
        RegexOptions.ECMAScript,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex SafeRequestId = new(
        "^[A-Za-z0-9._-]+$",
        RegexOptions.ECMAScript,
        TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// Extracts an HTTP status from an error (<c>getErrorStatus</c>, <c>utils/errors.ts:280-326</c>): the
    /// <see cref="ApiException.Status"/>, then an <c>HTTP_STATUS/NNN</c> marker in the message (SSE-embedded
    /// streaming errors where the stream opened with 200 OK). Only 100-599 count.
    /// </summary>
    public static int? GetErrorStatus(Exception? error)
    {
        if (error is null)
        {
            return null;
        }

        if (error is ApiException { Status: >= 100 and <= 599 } api)
        {
            return api.Status;
        }

        try
        {
            var match = HttpStatusMarker.Match(error.Message);
            if (match.Success && int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) is >= 100 and <= 599 and var parsed)
            {
                return parsed;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // a hostile message must not break error reporting
        }

        return null;
    }

    /// <summary>
    /// A display message for an error (<c>getErrorMessage</c>): the message, with the cause's message appended
    /// when it adds something, capped at 1000 characters.
    /// </summary>
    public static string GetErrorMessage(Exception error)
    {
        var message = error.Message;
        var detail = DescribeCause(error.InnerException);
        if (!string.IsNullOrEmpty(detail) && detail != message)
        {
            return Truncate($"{message} (cause: {detail})");
        }

        return Truncate(message);
    }

    private static string? DescribeCause(Exception? cause)
    {
        if (cause is null)
        {
            return null;
        }

        if (cause is AggregateException aggregate)
        {
            var inner = aggregate.InnerExceptions
                .Select(e => e.Message.Trim())
                .Where(m => m.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (inner.Count > 0)
            {
                return string.Join("; ", inner);
            }
        }

        var message = cause.Message.Trim();
        return message.Length > 0 ? message : null;
        // TODO(port): S-84 deep cause-chain walk and error-code prefixes of describeErrorCause — skipped because .NET exceptions carry no Node error codes; one level of InnerException is used
    }

    private static string Truncate(string message) =>
        message.Length <= MaxStringifiedErrorMessageLength
            ? message
            : message[..(MaxStringifiedErrorMessageLength - 3)] + "...";

    /// <summary>
    /// Resolves a provider request id for an error (<c>resolveApiErrorRequestId</c>): the
    /// <see cref="ApiException.RequestId"/> of the error or of an inner exception (bounded walk). An id outside
    /// <c>[A-Za-z0-9._-]+</c> is dropped rather than sanitised, so a hostile gateway cannot smuggle terminal
    /// escape sequences onto the error line.
    /// </summary>
    public static string? ResolveApiErrorRequestId(Exception? error)
    {
        var depth = 0;
        for (var current = error; current is not null; current = current.InnerException, depth++)
        {
            if (depth > MaxRequestIdCauseDepth)
            {
                return null;
            }

            if (current is not ApiException { RequestId: { } raw } || string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var candidate = raw.Trim();
            try
            {
                return SafeRequestId.IsMatch(candidate)
                    ? candidate[..Math.Min(candidate.Length, MaxRequestIdLength)]
                    : null;
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
        }

        return null;
    }
}
