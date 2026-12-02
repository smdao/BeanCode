using System.Globalization;
using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Providers;

/// <summary>
/// A streaming response went silent past the inactivity timeout (<c>StreamInactivityTimeoutError</c>,
/// <c>core/stream-guards.ts:31-52</c>). Carries transport code <c>ETIMEDOUT</c>, so retry classification treats
/// it like a real socket read timeout (plan D-02).
/// </summary>
public sealed class StreamInactivityTimeoutError : ApiException
{
    public StreamInactivityTimeoutError(int idleMs, int chunksReceived, double streamLifetimeMs)
        : base(BuildMessage(idleMs, chunksReceived, streamLifetimeMs))
    {
        IdleMs = idleMs;
        ChunksReceived = chunksReceived;
        StreamLifetimeMs = streamLifetimeMs;
        Transport = TransportCode.ETIMEDOUT;
    }

    public TransportCode Code => TransportCode.ETIMEDOUT;

    public int IdleMs { get; }

    public int ChunksReceived { get; }

    public double StreamLifetimeMs { get; }

    // The upstream text names upstream settings (modelProviders[...].generationConfig, OAuth models) that do not
    // exist in this port; the hint names this port's knobs instead (DEV-C16). The first sentence is unchanged.
    private static string BuildMessage(int idleMs, int chunksReceived, double streamLifetimeMs) =>
        $"No stream activity for {idleMs}ms after {chunksReceived} chunks "
        + $"(stream lifetime: {FormatMs(streamLifetimeMs)}ms). "
        + "Increase OpenAiGeneratorOptions.StreamIdleTimeoutMs, or set "
        + $"{StreamGuardSettings.IdleTimeoutEnvironmentVariable} when no explicit value is active. "
        + "Set the active value to 0 to disable it.";

    internal static string FormatMs(double ms) => Math.Round(ms).ToString("0", CultureInfo.InvariantCulture);
}

/// <summary>
/// A streaming response exceeded its upstream-wait budget without completing (<c>StreamLifetimeExceededError</c>,
/// <c>core/stream-guards.ts:66-83</c>). The cap charges accumulated time blocked waiting for the source, never the
/// consumer's processing time. Same retryable <c>ETIMEDOUT</c> code.
/// </summary>
public sealed class StreamLifetimeExceededError : ApiException
{
    public StreamLifetimeExceededError(int maxLifetimeMs, int chunksReceived, double streamLifetimeMs)
        : base(
            $"Stream exceeded its {maxLifetimeMs}ms upstream-wait cap after {chunksReceived} chunks without "
            + $"completing (wall clock: {StreamInactivityTimeoutError.FormatMs(streamLifetimeMs)}ms). Set "
            + $"{StreamGuardSettings.MaxLifetimeEnvironmentVariable} to increase this cap (or 0 to disable it).")
    {
        MaxLifetimeMs = maxLifetimeMs;
        ChunksReceived = chunksReceived;
        StreamLifetimeMs = streamLifetimeMs;
        Transport = TransportCode.ETIMEDOUT;
    }

    public TransportCode Code => TransportCode.ETIMEDOUT;

    public int MaxLifetimeMs { get; }

    public int ChunksReceived { get; }

    public double StreamLifetimeMs { get; }
}

/// <summary>Both resolved guard timeouts (milliseconds; <c>&lt;= 0</c> disables a guard).</summary>
public readonly record struct StreamGuardLimits(int IdleMs, int MaxLifetimeMs);

/// <summary>
/// Resolution of the two stream-guard timeouts (<c>resolveStreamGuardMs</c>, <c>core/stream-guards.ts:91-158</c>;
/// defaults and env names from <c>openaiContentGenerator/constants.ts</c>). Precedence for both guards: an explicit
/// value (wins, including <c>0</c>/negative to disable) &gt; the environment variable &gt; the built-in default.
/// A malformed explicit value or environment value is ignored with a debug-log warning, never a failure.
/// </summary>
public static class StreamGuardSettings
{
    public const int DefaultStreamIdleTimeoutMs = 240000;

    public const int DefaultStreamMaxLifetimeMs = 900000;

    /// <summary>The largest accepted value (2^31 - 1 ms, the JS timer ceiling that upstream also enforces).</summary>
    public const int MaxStreamGuardTimeoutMs = int.MaxValue;

    public const string IdleTimeoutEnvironmentVariable = "BEANCODE_STREAM_IDLE_TIMEOUT_MS";

    public const string MaxLifetimeEnvironmentVariable = "BEANCODE_STREAM_MAX_LIFETIME_MS";

    private static readonly DebugLogger Logger = DebugLogger.Create("STREAM_GUARDS");

    public static StreamGuardLimits Resolve(
        long? streamIdleTimeoutMs,
        long? streamMaxLifetimeMs,
        Func<string, string?>? getEnvironmentVariable = null) =>
        new(
            ResolveStreamIdleTimeoutMs(streamIdleTimeoutMs, getEnvironmentVariable),
            ResolveStreamMaxLifetimeMs(streamMaxLifetimeMs, getEnvironmentVariable));

    public static int ResolveStreamIdleTimeoutMs(long? configured, Func<string, string?>? getEnvironmentVariable = null) =>
        ResolveStreamGuardMs(
            configured,
            "streamIdleTimeoutMs",
            IdleTimeoutEnvironmentVariable,
            DefaultStreamIdleTimeoutMs,
            getEnvironmentVariable);

    public static int ResolveStreamMaxLifetimeMs(long? configured, Func<string, string?>? getEnvironmentVariable = null) =>
        ResolveStreamGuardMs(
            configured,
            "streamMaxLifetimeMs",
            MaxLifetimeEnvironmentVariable,
            DefaultStreamMaxLifetimeMs,
            getEnvironmentVariable);

    private static int ResolveStreamGuardMs(
        long? fromConfig,
        string configLabel,
        string envName,
        int defaultMs,
        Func<string, string?>? getEnvironmentVariable)
    {
        // 1. An explicit value wins. <= 0 disables the guard; values above the ceiling are rejected.
        if (fromConfig is { } configured)
        {
            if (configured <= MaxStreamGuardTimeoutMs)
            {
                return (int)Math.Max(configured, int.MinValue);
            }

            Logger.Warn(
                $"[beancode-harness] Ignoring out-of-range{configLabel}={configured} "
                + $"(expected an integer in (-inf, {MaxStreamGuardTimeoutMs}]); falling back to {envName}/default.");
        }

        // 2. The environment knob: strict decimal digits only (no sign, hex, exponent, float), so a typo cannot
        //    silently become a surprising timeout. 0 disables; values above the ceiling are rejected.
        var raw = (getEnvironmentVariable ?? Environment.GetEnvironmentVariable)(envName);
        var trimmed = raw is null ? null : JsCompat.Trim(raw);
        if (!string.IsNullOrEmpty(trimmed))
        {
            if (TryParseDecimalDigits(trimmed, out var parsed) && parsed <= MaxStreamGuardTimeoutMs)
            {
                return (int)parsed;
            }

            Logger.Warn(
                $"[beancode-harness] Ignoring invalid{envName}=\"{raw}\" (expected an integer of milliseconds in "
                + $"[0, {MaxStreamGuardTimeoutMs}]); using default {defaultMs}ms.");
        }

        return defaultMs;
    }

    // JS /^\d+$/ is ASCII digits only; .NET's \d and $ differ, so scan by hand (trap T-05).
    private static bool TryParseDecimalDigits(string text, out long value)
    {
        value = 0;
        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        var digits = text.TrimStart('0');
        if (digits.Length == 0)
        {
            return true;
        }

        if (digits.Length > 18)
        {
            value = long.MaxValue; // far above the ceiling; rejected by the caller
            return true;
        }

        value = long.Parse(digits, CultureInfo.InvariantCulture);
        return true;
    }
}

/// <summary>
/// Stream-safety guards (<c>withStreamGuards</c>, <c>core/stream-guards.ts:160-296</c>): the SDK-level request
/// timeout only bounds connect + first response, so a stream that returns 200 and then goes silent, or one that is
/// drip-fed forever (issue #8597), needs these two watchdogs.
/// </summary>
public static class StreamGuards
{
    /// <summary>
    /// Wraps <paramref name="source"/> with an inactivity watchdog and a lifetime cap; <c>&lt;= 0</c> disables a guard
    /// independently and both disabled passes the source through untouched.
    /// </summary>
    /// <param name="abortRequest">
    /// Aborts the underlying request (cancels the token the source reads with) so the socket is freed. Called when a
    /// guard trips and, last, when the iteration ends or is abandoned.
    /// </param>
    /// <param name="parent">
    /// The caller's token. A cancelled caller wins over a guard trip: <see cref="OperationCanceledException"/> is
    /// thrown instead of the retryable timeout error.
    /// </param>
    /// <param name="timeProvider">A monotonic clock and timer factory; defaults to <see cref="TimeProvider.System"/>.</param>
    public static IAsyncEnumerable<T> WithGuardsAsync<T>(
        IAsyncEnumerable<T> source,
        int idleMs,
        int maxLifetimeMs,
        Action abortRequest,
        CancellationToken parent = default,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(abortRequest);

        // Both guards off: the invariant must live here, not only in the caller — with both disabled the wait
        // would be infinite and every stream would die instantly with a bogus lifetime error.
        if (idleMs <= 0 && maxLifetimeMs <= 0)
        {
            return source;
        }

        return Guard(source, idleMs, maxLifetimeMs, abortRequest, parent, timeProvider ?? TimeProvider.System);
    }

    private static async IAsyncEnumerable<T> Guard<T>(
        IAsyncEnumerable<T> source,
        int idleMs,
        int maxLifetimeMs,
        Action abortRequest,
        CancellationToken parent,
        TimeProvider time,
        [EnumeratorCancellation] CancellationToken enumeratorCancellation = default)
    {
        var it = source.GetAsyncEnumerator(enumeratorCancellation);

        // Monotonic, never DateTime.UtcNow: a clock step must neither kill a healthy generation nor disable the cap.
        var streamStartedAt = time.GetTimestamp();

        // The lifetime cap is on ACCUMULATED UPSTREAM-WAIT — the time this loop spends blocked in MoveNextAsync.
        // It is deliberately not end-to-end delivery time: an upstream that finished and buffered its chunks owes
        // nothing however slowly the consumer drains.
        double upstreamMs = 0;
        var chunksReceived = 0;
        Task<bool>? orphanedMoveNext = null;
        try
        {
            while (true)
            {
                var remainingMs = maxLifetimeMs > 0 ? maxLifetimeMs - upstreamMs : double.PositiveInfinity;

                // The upstream-wait budget is already spent; a further wait can only lose.
                if (remainingMs <= 0)
                {
                    parent.ThrowIfCancellationRequested(); // a user cancellation wins over the retryable ETIMEDOUT
                    abortRequest();
                    throw new StreamLifetimeExceededError(maxLifetimeMs, chunksReceived, ElapsedMs(time, streamStartedAt));
                }

                // Stamped before the call: MoveNextAsync can do real work synchronously, and that is upstream wait too.
                var awaitedAt = time.GetTimestamp();
                var moveNext = it.MoveNextAsync();
                bool hasNext;
                if (moveNext.IsCompleted)
                {
                    hasNext = await moveNext.ConfigureAwait(false);
                }
                else
                {
                    var nextTask = moveNext.AsTask();
                    var idleIn = idleMs > 0 ? idleMs : double.PositiveInfinity;
                    var wait = Math.Min(idleIn, remainingMs);
                    using var timerCts = new CancellationTokenSource();
                    var timeout = Task.Delay(TimeSpan.FromMilliseconds(Math.Max(wait, 0)), time, timerCts.Token);
                    var winner = await Task.WhenAny(nextTask, timeout).ConfigureAwait(false);
                    if (!ReferenceEquals(winner, nextTask))
                    {
                        // The timer won. The orphaned MoveNextAsync completes (cancelled) once abortRequest()
                        // aborts the request; it is observed and the enumerator disposed in the finally block.
                        orphanedMoveNext = nextTask;
                        parent.ThrowIfCancellationRequested();
                        abortRequest();
                        if (remainingMs <= idleIn)
                        {
                            throw new StreamLifetimeExceededError(maxLifetimeMs, chunksReceived, ElapsedMs(time, streamStartedAt));
                        }

                        throw new StreamInactivityTimeoutError(idleMs, chunksReceived, ElapsedMs(time, streamStartedAt));
                    }

                    await timerCts.CancelAsync().ConfigureAwait(false);
                    hasNext = await nextTask.ConfigureAwait(false);
                }

                if (!hasNext)
                {
                    yield break;
                }

                // Charge only the time this chunk took to arrive — the upstream latency — never the time the
                // consumer spent after the previous yield.
                upstreamMs += ElapsedMs(time, awaitedAt);
                chunksReceived++;
                yield return it.Current;
            }
        }
        finally
        {
            try
            {
                abortRequest();
            }
            finally
            {
                await DisposeQuietlyAsync(it, orphanedMoveNext).ConfigureAwait(false);
            }
        }
    }

    private static double ElapsedMs(TimeProvider time, long startTimestamp) =>
        time.GetElapsedTime(startTimestamp, time.GetTimestamp()).TotalMilliseconds;

    // The abort above is the cleanup that matters; ignore disposal failures. While a MoveNextAsync is still
    // pending, an async iterator must not be disposed, so disposal waits for it in the background.
    private static async ValueTask DisposeQuietlyAsync<T>(IAsyncEnumerator<T> iterator, Task<bool>? orphanedMoveNext)
    {
        if (orphanedMoveNext is { IsCompleted: false })
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await orphanedMoveNext.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // the orphaned wait ends with the abort; its failure is expected and must stay unobserved-safe
                }

                await TryDisposeAsync(iterator).ConfigureAwait(false);
            });
            return;
        }

        if (orphanedMoveNext is { IsFaulted: true })
        {
            _ = orphanedMoveNext.Exception; // observe
        }

        await TryDisposeAsync(iterator).ConfigureAwait(false);
    }

    private static async ValueTask TryDisposeAsync<T>(IAsyncEnumerator<T> iterator)
    {
        try
        {
            await iterator.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // see DisposeQuietlyAsync
        }
    }
}
