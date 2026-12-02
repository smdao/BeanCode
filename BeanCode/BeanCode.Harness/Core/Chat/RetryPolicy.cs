using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Core.Chat;

/// <summary>How a <c>Retry-After</c> hint combines with the exponential delay (<c>RetryAfterMode</c>).</summary>
public enum RetryAfterMode
{
    /// <summary>Do not look at Retry-After.</summary>
    Ignore,

    /// <summary>Use Retry-After as a floor on the exponential delay.</summary>
    Minimum,
}

/// <summary><c>RetryDelayPolicyOptions</c> (<c>utils/retryPolicy.ts:20-29</c>).</summary>
public sealed class RetryDelayPolicyOptions
{
    public required int Attempt { get; init; }

    public required double InitialDelayMs { get; init; }

    public required double MaxDelayMs { get; init; }

    public Exception? Error { get; init; }

    public RetryAfterMode RetryAfterMode { get; init; } = RetryAfterMode.Ignore;

    public double? RetryAfterMaxDelayMs { get; init; }

    public double JitterRatio { get; init; }

    /// <summary>Uniform random in [0, 1); only used when <see cref="JitterRatio"/> is positive. Defaults to <see cref="Random.Shared"/>.</summary>
    public Func<double>? Random { get; init; }
}

/// <summary>Defaults of the rate-limit retry of the send loop (<c>RATE_LIMIT_RETRY_OPTIONS</c>, <c>llm-chat.ts:1574-1578</c>).</summary>
public static class RateLimitRetryDefaults
{
    public const int MaxRetries = 10;

    public const int InitialDelayMs = 60_000;

    public const int MaxDelayMs = 5 * 60 * 1000;
}

/// <summary>The shared exponential-backoff policy (<c>utils/retryPolicy.ts</c>).</summary>
public static class RetryPolicy
{
    /// <summary>
    /// The largest delay a timer can represent (Node's <c>setTimeout</c> ceiling). Kept as the cap of every computed
    /// delay so a hostile <c>Retry-After</c> cannot park the session for days.
    /// </summary>
    public const double MaxTimeoutMs = 2_147_483_647;

    /// <summary>
    /// <c>getRetryDelayMs</c>: <c>initial * 2^(attempt-1)</c> (exponent capped at 31) capped at <c>MaxDelayMs</c>;
    /// <c>Retry-After</c> (when its mode is <see cref="RetryAfterMode.Minimum"/>) is a floor, itself capped at
    /// <c>RetryAfterMaxDelayMs ?? MaxDelayMs</c>; jitter applies only when no Retry-After was honoured.
    /// </summary>
    public static double GetRetryDelayMs(RetryDelayPolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var normalizedAttempt = Math.Max(1, options.Attempt);
        var delayCeilingMs = Math.Min(options.MaxDelayMs, MaxTimeoutMs);
        var exponent = Math.Min(normalizedAttempt - 1, 31);
        var cappedExponentialDelayMs = Math.Min(options.InitialDelayMs * Math.Pow(2, exponent), delayCeilingMs);
        var retryAfterMs = options.RetryAfterMode == RetryAfterMode.Ignore ? null : GetRetryAfterDelayMs(options.Error);

        if (retryAfterMs is > 0)
        {
            var retryAfterCapMs = Math.Min(options.RetryAfterMaxDelayMs ?? options.MaxDelayMs, MaxTimeoutMs);
            var cappedRetryAfterMs = Math.Min(retryAfterMs.Value, retryAfterCapMs);
            return Math.Max(cappedExponentialDelayMs, cappedRetryAfterMs);
        }

        if (options.JitterRatio <= 0)
        {
            return cappedExponentialDelayMs;
        }

        var random = options.Random ?? (() => System.Random.Shared.NextDouble());
        var jitter = cappedExponentialDelayMs * options.JitterRatio * ((random() * 2) - 1);
        return Math.Min(Math.Max(0, cappedExponentialDelayMs + jitter), delayCeilingMs);
    }

    /// <summary>
    /// <c>getRetryAfterDelayMs</c>: the provider's wait hint (<c>Retry-After</c> / <c>retry-after-ms</c>, already
    /// parsed by the HTTP layer into <see cref="ApiException.RetryAfter"/>, also found on a nested exception),
    /// in milliseconds capped at <see cref="MaxTimeoutMs"/>; <c>null</c> when there is none.
    /// </summary>
    public static double? GetRetryAfterDelayMs(Exception? error)
    {
        var depth = 0;
        for (var current = error; current is not null && depth <= 4; current = current.InnerException, depth++)
        {
            if (current is ApiException { RetryAfter: { } retryAfter })
            {
                var ms = retryAfter.TotalMilliseconds;
                return double.IsNaN(ms) ? null : Math.Min(Math.Max(ms, 0), MaxTimeoutMs);
            }
        }

        return null;
    }

    /// <summary><c>getRateLimitRetryDelayMs</c> (<c>utils/rateLimit.ts:163-175</c>): Retry-After is a floor capped at <c>maxDelayMs</c>.</summary>
    public static double GetRateLimitRetryDelayMs(int attempt, double initialDelayMs, double maxDelayMs, Exception? error) =>
        GetRetryDelayMs(new RetryDelayPolicyOptions
        {
            Attempt = attempt,
            InitialDelayMs = initialDelayMs,
            MaxDelayMs = maxDelayMs,
            RetryAfterMode = RetryAfterMode.Minimum,
            RetryAfterMaxDelayMs = maxDelayMs,
            Error = error,
        });
}
