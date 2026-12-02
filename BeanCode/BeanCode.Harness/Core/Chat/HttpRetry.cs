using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Providers;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Chat;

/// <summary>Failure of a permanent quota exhaustion (carries no status, so nothing retries it).</summary>
public sealed class QuotaExhaustedException(string message, Exception cause) : Exception(message, cause);

/// <summary>Information passed to <see cref="HttpRetryOptions.OnRetry"/> after each failed attempt (<c>RetryAttemptInfo</c>).</summary>
public sealed record RetryAttemptInfo(int Attempt, Exception Error, int? ErrorStatus, double DelayMs);

/// <summary>
/// The knobs of <see cref="HttpRetry.RetryWithBackoffAsync{T}"/> (<c>RetryOptions</c>, <c>utils/retry.ts:62-100</c>); the
/// defaults are upstream's <c>DEFAULT_RETRY_OPTIONS</c>: 7 attempts, 1500 ms initial delay, 30000 ms cap.
/// </summary>
public sealed class HttpRetryOptions
{
    public HttpRetryOptions()
    {
    }

    public HttpRetryOptions(int maxAttempts, int initialDelayMs, int maxDelayMs)
    {
        MaxAttempts = maxAttempts;
        InitialDelayMs = initialDelayMs;
        MaxDelayMs = maxDelayMs;
    }

    public int MaxAttempts { get; init; } = 7;

    public int InitialDelayMs { get; init; } = 1500;

    public int MaxDelayMs { get; init; } = 30_000;

    /// <summary>Retry on exactly one attempt (no retries).</summary>
    public bool SingleAttempt { get; init; }

    /// <summary>The caller's retry predicate; <c>null</c> uses <see cref="HttpRetry.DefaultShouldRetry"/>.</summary>
    public Func<Exception, bool>? ShouldRetryOnError { get; init; }

    public IReadOnlyList<int>? ExtraRetryErrorCodes { get; init; }

    /// <summary>Fraction of the delay randomised (upstream uses 0.3); set to 0 for exact delays.</summary>
    public double JitterRatio { get; init; } = 0.3;

    /// <summary>Uniform random in [0, 1) for the jitter; defaults to <see cref="Random.Shared"/>. Tests inject a constant.</summary>
    public Func<double>? Random { get; init; }

    /// <summary>Called once per failed attempt after the delay is computed, before the wait (errors are swallowed).</summary>
    public Action<RetryAttemptInfo>? OnRetry { get; init; }

    // TODO(port): S-88 retryWithBackoff persistent/unattended mode (heartbeat, 6 h cap), shouldRetryOnContent, retry-wait observer and retryContext — skipped because they serve unattended hosted runs and telemetry
}

/// <summary>
/// HTTP-establishment retry (<c>retryWithBackoff</c>, <c>utils/retry.ts</c>, plan D-17): a single 429/503 at connect time
/// must not fail the turn. Covers only the time until the stream is established; failures while reading it belong to the
/// send loop.
/// </summary>
public static class HttpRetry
{
    private static readonly DebugLogger Logger = DebugLogger.Create("RETRY");

    /// <summary>
    /// <c>defaultShouldRetry</c>: 5xx, rate limits, transport failures and status-less upstream bodies with a request id.
    /// </summary>
    public static bool DefaultShouldRetry(Exception error, IReadOnlyList<int>? extraRetryErrorCodes = null)
    {
        var status = ErrorUtils.GetErrorStatus(error);
        if (status is >= 500 and < 600)
        {
            return true;
        }

        return RetryErrorClassifier.IsRetryableUpstreamError(error, extraRetryErrorCodes);
    }

    /// <summary>
    /// The predicate the chat's establishment retry uses (<c>llm-chat.ts:6300-6330</c>): schema-depth and invalid-argument
    /// messages never retry; a 400 retries only when it wraps a network failure; 429 and 5xx retry; everything else is
    /// decided by <see cref="RetryErrorClassifier.IsRetryableUpstreamError"/>.
    /// </summary>
    public static bool ShouldRetryEstablishment(Exception error, IReadOnlyList<int>? extraRetryErrorCodes = null)
    {
        if (ProviderErrors.IsSchemaDepthError(error.Message) || ProviderErrors.IsInvalidArgumentError(error.Message))
        {
            return false;
        }

        var status = ErrorUtils.GetErrorStatus(error);
        if (status == 400)
        {
            // A provider-body-less 400 wrapping a low-level network failure classifies as transport and is transient;
            // genuine client 400s stay kind http and fail fast.
            return RetryErrorClassifier.Classify(error, new RetryErrorClassificationContext { ExtraRetryErrorCodes = extraRetryErrorCodes }).Kind
                == Events.RetryErrorKind.Transport;
        }

        if (status == 429)
        {
            return true;
        }

        if (status is >= 500 and < 600)
        {
            return true;
        }

        return RetryErrorClassifier.IsRetryableUpstreamError(error, extraRetryErrorCodes);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> and retries it with exponential backoff while the error is retryable. A
    /// <c>Retry-After</c> on a 429/503 is honoured exactly (and restarts the ladder); otherwise the delay doubles from
    /// <see cref="HttpRetryOptions.InitialDelayMs"/> up to <see cref="HttpRetryOptions.MaxDelayMs"/> with jitter. An abort is
    /// never retried; a permanent quota exhaustion fails fast with <see cref="QuotaExhaustedException"/>.
    /// </summary>
    public static async Task<T> RetryWithBackoffAsync<T>(
        Func<Task<T>> operation,
        HttpRetryOptions? options,
        IDelayProvider delayProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(delayProvider);
        options ??= new HttpRetryOptions();
        if (options.MaxAttempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "maxAttempts must be a positive number.");
        }

        var maxAttempts = options.SingleAttempt ? 1 : options.MaxAttempts;
        double currentDelay = options.InitialDelayMs;
        var attempt = 0;
        var iterationCount = 0;

        while (attempt < maxAttempts)
        {
            attempt++;
            iterationCount++;
            cancellationToken.ThrowIfCancellationRequested();

            Exception error;
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                error = e;
            }

            var errorStatus = ErrorUtils.GetErrorStatus(error);

            if (ProviderErrors.IsQuotaExhaustedError(error))
            {
                Logger.Error("Quota exhausted, fast-failing");
                throw new QuotaExhaustedException(ProviderErrors.FormatQuotaExhaustedMessage(error), error);
            }

            var callerAllowsRetry = options.ShouldRetryOnError is { } custom
                ? custom(error)
                : DefaultShouldRetry(error, options.ExtraRetryErrorCodes);
            if (attempt >= maxAttempts || !callerAllowsRetry)
            {
                throw RethrowPreservingStack(error);
            }

            var retryAfterMs = errorStatus is 429 or 503 ? RetryPolicy.GetRetryAfterDelayMs(error) : null;

            double actualDelayMs;
            if (retryAfterMs is > 0)
            {
                // The server named the wait: honour it exactly and restart the ladder.
                actualDelayMs = retryAfterMs.Value;
                currentDelay = options.InitialDelayMs;
                Logger.Warn($"Attempt {attempt} failed with status {errorStatus}. Retrying after explicit delay of {retryAfterMs}ms...");
            }
            else
            {
                actualDelayMs = RetryPolicy.GetRetryDelayMs(new RetryDelayPolicyOptions
                {
                    Attempt = 1,
                    InitialDelayMs = currentDelay,
                    MaxDelayMs = options.MaxDelayMs,
                    JitterRatio = options.JitterRatio,
                    Random = options.Random,
                });
                currentDelay = Math.Min(options.MaxDelayMs, currentDelay * 2);
                Logger.Warn($"Attempt {attempt} failed{(errorStatus is null ? string.Empty : $" with status {errorStatus}")}. Retrying with backoff in {Math.Ceiling(actualDelayMs / 1000)}s...");
            }

            try
            {
                options.OnRetry?.Invoke(new RetryAttemptInfo(iterationCount, error, errorStatus, actualDelayMs));
            }
            catch (Exception callbackError)
            {
                Logger.Warn($"onRetry callback threw (swallowed): {callbackError.Message}");
            }

            await delayProvider.DelayAsync(TimeSpan.FromMilliseconds(actualDelayMs), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Retry attempts exhausted");
    }

    private static Exception RethrowPreservingStack(Exception error)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return error;
    }
}
