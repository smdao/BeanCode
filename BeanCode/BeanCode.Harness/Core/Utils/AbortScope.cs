namespace BeanCode.Harness.Core.Utils;

/// <summary>Why a scope was cancelled (the <c>signal.reason</c> of upstream, plan D-28).</summary>
public enum AbortReason
{
    /// <summary>The user cancelled the call.</summary>
    UserCancel,

    /// <summary>The call's own timeout elapsed.</summary>
    Timeout,

    /// <summary>The call was promoted to run in the background (Phase 3; reserved).</summary>
    Background,
}

/// <summary>
/// A cancellation scope that remembers WHY it was cancelled (<c>AbortController</c> + <c>signal.reason</c>): the shell tool tells
/// a timeout from a user cancel by <see cref="Reason"/> (<c>shell.ts:4147-4153</c>). Linked to a parent token (the user's), with
/// an optional timeout that cancels with <see cref="AbortReason.Timeout"/>. The first reason wins; a parent cancellation counts as
/// <see cref="AbortReason.UserCancel"/> unless the scope itself was cancelled first.
/// </summary>
public sealed class AbortScope : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly CancellationTokenRegistration _parentRegistration;
    private readonly ITimer? _timer;
    private int _reason = -1;

    private AbortScope(CancellationToken parent, TimeSpan? timeout, TimeProvider? timeProvider)
    {
        // The source has no timer of its own: every cancellation, the timeout included, goes through Cancel(), which records
        // the reason BEFORE the token is cancelled. (A reason stored by a callback registered on the token is not safe: callbacks
        // run in reverse registration order, so an awaiter registered later can resume before the reason is stored.)
        _source = new CancellationTokenSource();
        Token = _source.Token;
        if (timeout is { } limit)
        {
            _timer = (timeProvider ?? TimeProvider.System).CreateTimer(
                static state => ((AbortScope)state!).Cancel(AbortReason.Timeout),
                this,
                limit,
                Timeout.InfiniteTimeSpan);
        }

        _parentRegistration = parent.CanBeCanceled ? parent.Register(static state => ((AbortScope)state!).Cancel(AbortReason.UserCancel), this) : default;
    }

    /// <summary>The token that fires on user cancellation or timeout.</summary>
    public CancellationToken Token { get; }

    /// <summary>
    /// The reason the scope was cancelled, or <c>null</c> while it was not. A cancellation that came from the parent token is a
    /// user cancel; one that came from the timeout is <see cref="AbortReason.Timeout"/>. Once <see cref="Token"/> reports a
    /// cancellation the reason is already set.
    /// </summary>
    public AbortReason? Reason => Volatile.Read(ref _reason) is var value and >= 0 ? (AbortReason)value : null;

    /// <summary>Links a new scope to <paramref name="parent"/>, optionally with a timeout.</summary>
    public static AbortScope Linked(CancellationToken parent, TimeSpan? timeout = null, TimeProvider? timeProvider = null) =>
        new(parent, timeout, timeProvider);

    /// <summary>Cancels the scope with <paramref name="reason"/> (the first reason set wins).</summary>
    public void Cancel(AbortReason reason)
    {
        // The reason is published before the token fires, so any continuation that observes the cancellation also sees the reason.
        Interlocked.CompareExchange(ref _reason, (int)reason, -1);
        try
        {
            _source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // disposed while a late cancel arrived
        }
    }

    public void Dispose()
    {
        _parentRegistration.Dispose();
        _timer?.Dispose();
        _source.Dispose();
    }
}
