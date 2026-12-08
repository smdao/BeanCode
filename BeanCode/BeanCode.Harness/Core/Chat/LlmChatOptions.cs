namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Retry budgets and limits of <see cref="LlmChat"/>. The defaults are upstream's numbers (plan Appendix A); they are
/// options only so a host (or a test) can shorten them (plan A-21).
/// </summary>
public sealed class LlmChatOptions
{
    /// <summary>Replay attempts after a stream error before any content was delivered (<c>STREAM_RETRY_CONFIG.maxRetries</c>); delay <c>ReplayInitialDelayMs × attempt</c>.</summary>
    public int ReplayMaxRetries { get; init; } = 2;

    public int ReplayInitialDelayMs { get; init; } = 1000;

    /// <summary>Continuations after a mid-stream cut that already delivered text (<c>maxContinuationRetries</c>); delay <c>ReplayInitialDelayMs × count</c>.</summary>
    public int ContinuationMaxRetries { get; init; } = 3;

    /// <summary>Budget of transient invalid-stream errors (<c>INVALID_STREAM_RETRY_CONFIG.transientMaxRetries</c>).</summary>
    public int InvalidStreamTransientMaxRetries { get; init; } = 4;

    /// <summary>Independent budget of leaked-protocol-tag streams (<c>protocolTagLeakMaxRetries</c>).</summary>
    public int InvalidStreamProtocolTagLeakMaxRetries { get; init; } = 2;

    /// <summary>Delay of an invalid-stream retry is <c>InvalidStreamInitialDelayMs × count</c>.</summary>
    public int InvalidStreamInitialDelayMs { get; init; } = 2000;

    /// <summary>Rate-limit retries of the stream (<c>RATE_LIMIT_RETRY_OPTIONS</c>): exponential from the initial delay, capped, with Retry-After as a floor.</summary>
    public int RateLimitMaxRetries { get; init; } = RateLimitRetryDefaults.MaxRetries;

    public int RateLimitInitialDelayMs { get; init; } = RateLimitRetryDefaults.InitialDelayMs;

    public int RateLimitMaxDelayMs { get; init; } = RateLimitRetryDefaults.MaxDelayMs;

    /// <summary>Retry of the HTTP establishment (<c>retryWithBackoff</c> defaults: 7 attempts, 1500 ms, 30000 ms).</summary>
    public HttpRetryOptions Http { get; init; } = new(7, 1500, 30_000);

    /// <summary><c>MAX_OUTPUT_RECOVERY_ATTEMPTS</c>.</summary>
    public int MaxOutputRecoveryAttempts { get; init; } = 3;

    /// <summary>The limit of the one-shot MAX_TOKENS escalation (<c>ESCALATED_MAX_TOKENS</c>).</summary>
    public int EscalatedMaxTokens { get; init; } = TokenLimits.EscalatedMaxTokens;

    /// <summary>
    /// The max-output-tokens limit assumed for a request that does not carry one, used only to decide whether the escalation
    /// raises it (<c>defaultOutputCeiling</c> of an unknown model). The request itself carries no limit then.
    /// </summary>
    public int DefaultOutputTokenCeiling { get; init; } = TokenLimits.DefaultOutputTokenLimit;

    /// <summary>
    /// A max-output-tokens value the user configured (<c>samplingParams.max_tokens</c> or
    /// <c>BEANCODE_MAX_OUTPUT_TOKENS</c>); when set, a MAX_TOKENS finish is neither escalated nor recovered.
    /// <see cref="TokenLimits.ReadMaxOutputTokensFromEnvironment"/> reads the environment variable.
    /// </summary>
    public int? UserMaxOutputTokens { get; init; }

    /// <summary>Extra status/provider codes treated as rate limits (<c>retryErrorCodes</c>).</summary>
    public IReadOnlyList<int>? ExtraRateLimitCodes { get; init; }

    // TODO(port): S-40 context-window sizing (clampOutputTokensToWindow, ESTIMATE_CLAMP_OVERHEAD_PAD), auto/hard/reactive compression and route-scoped token counts — skipped because compression is Phase 2 (spec §1.4); the escalation limit is not clamped to a window
}
