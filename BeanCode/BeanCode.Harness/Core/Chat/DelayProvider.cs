namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Waits between retry attempts (plan A-17). Production code uses <see cref="SystemDelayProvider"/>; tests inject a
/// recording provider so retry delays are asserted without waiting.
/// </summary>
public interface IDelayProvider
{
    /// <summary>Completes after <paramref name="delay"/>, or throws <see cref="OperationCanceledException"/> when cancelled first.</summary>
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

/// <summary>The real clock (<see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/>).</summary>
public sealed class SystemDelayProvider(TimeProvider? timeProvider = null) : IDelayProvider
{
    public static SystemDelayProvider Instance { get; } = new();

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, _timeProvider, cancellationToken);
}

/// <summary>
/// A wait that can be cut short (the <c>delay()</c> helper of <c>llm-chat.ts:1588-1633</c>): <see cref="Task"/>
/// completes normally when the delay elapses or <see cref="Skip"/> is called, and throws
/// <see cref="OperationCanceledException"/> when the caller's token fires first.
/// </summary>
public sealed class SkippableDelay
{
    private readonly CancellationTokenSource _skip;
    private readonly Lock _gate = new();
    private bool _finished;

    public SkippableDelay(IDelayProvider provider, TimeSpan delay, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _skip = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task = RunAsync(provider, delay, cancellationToken);
    }

    public Task Task { get; }

    /// <summary>Resolves the wait early so the retry happens immediately. Safe to call at any time and more than once.</summary>
    public void Skip()
    {
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }

            try
            {
                _skip.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // finished concurrently
            }
        }
    }

    private async Task RunAsync(IDelayProvider provider, TimeSpan delay, CancellationToken caller)
    {
        try
        {
            caller.ThrowIfCancellationRequested();
            await provider.DelayAsync(delay, _skip.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            // Skipped: the linked token fired, the caller's did not.
        }
        finally
        {
            lock (_gate)
            {
                _finished = true;
                _skip.Dispose();
            }
        }
    }
}
