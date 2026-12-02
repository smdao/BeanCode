using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Events;

/// <summary>Information about an upcoming retry (<c>utils/rateLimit.ts:18-29</c>).</summary>
public sealed class RetryInfo
{
    /// <summary>Formatted error message for display.</summary>
    public string? Message { get; init; }

    /// <summary>Current retry attempt (1-based).</summary>
    public required int Attempt { get; init; }

    /// <summary>Max retries allowed.</summary>
    public required int MaxRetries { get; init; }

    /// <summary>Delay in milliseconds before the retry happens.</summary>
    public required int DelayMs { get; init; }

    /// <summary>When called, resolves the delay early so the retry happens immediately.</summary>
    public Action SkipDelay { get; init; } = static () => { };
}

public enum RetryErrorKind
{
    [JsonStringEnumMemberName("http")] Http,
    [JsonStringEnumMemberName("sse-provider")] SseProvider,
    [JsonStringEnumMemberName("provider")] Provider,
    [JsonStringEnumMemberName("transport")] Transport,
    [JsonStringEnumMemberName("abort")] Abort,
    [JsonStringEnumMemberName("provider-business")] ProviderBusiness,
    [JsonStringEnumMemberName("unknown")] Unknown,
}

/// <summary>
/// Allowlisted scalar classification for headless/operator diagnostics
/// (<c>RetryDiagnostics</c>, <c>utils/retryErrorClassification.ts:47-52</c>).
/// </summary>
public sealed record RetryDiagnostics
{
    public required RetryErrorKind Kind { get; init; }

    public required string Reason { get; init; }

    public string? TransportCode { get; init; }

    public int? StatusCode { get; init; }
}
