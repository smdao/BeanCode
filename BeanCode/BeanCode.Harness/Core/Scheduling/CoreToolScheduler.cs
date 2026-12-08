using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Scheduling;

/// <summary>
/// Runs batches of tool calls (<c>CoreToolScheduler</c>, <c>core/coreToolScheduler.ts</c>), reduced for Phase 1 (plan WP8): intake and
/// validation, the L3→L5 permission flow, approval, partitioned execution (consecutive concurrency-safe calls in parallel, everything else one
/// at a time), truncation and persistence of oversized output, completion. One batch at a time; a batch scheduled meanwhile is queued.
/// </summary>
/// <remarks>
/// <para>
/// <b>Lock discipline (trap T-03).</b> One <see cref="System.Threading.Lock"/> (<c>_gate</c>) guards the call list, the request queue, the
/// busy flags and the pending invocation releases. <see cref="SetStatusInternal"/> is the only code that replaces a call: it swaps the list
/// element for a new immutable record and takes the snapshot inside the lock. NOTHING that can call user code runs under the lock: no
/// callback, no tool, no approval, no <c>await</c>. Snapshots are queued inside the lock and delivered to
/// <see cref="CoreToolSchedulerOptions.OnToolCallsUpdate"/> after it is released, EVERY one and in order, by whichever thread finds nobody
/// delivering (a single "pump"): the observer runs with no lock held, and a thread that causes a transition never waits for another thread's
/// observer — it only queues its snapshot.
/// </para>
/// <para>
/// <b>Security.</b> A call that is denied never reaches <c>scheduled</c>, so its tool is never invoked; deny always wins, an explicit user
/// interaction cannot be satisfied by a rule or a mode, a failure anywhere in the permission flow fails the call closed, and a missing
/// <see cref="ToolCallRequestInfo.ExecutionOrigin"/> is the model's. The arguments are cloned at intake (trap T-04).
/// </para>
/// </remarks>
public sealed partial class CoreToolScheduler
{
    private static readonly DebugLogger Logger = DebugLogger.Create("TOOL_SCHEDULER");

    private readonly CoreToolSchedulerOptions _options;
    private readonly HarnessConfig _config;
    private readonly IToolRegistry _registry;
    private readonly TimeProvider _time;
    private readonly ValidationRetryTracker _retry;

    // ---- state guarded by _gate -------------------------------------------------------------------------------------------
    private readonly Lock _gate = new();
    private readonly List<ToolCall> _toolCalls = [];
    private readonly List<QueuedRequest> _requestQueue = [];
    private readonly List<Task> _invocationReleases = [];
    private bool _isScheduling;
    private bool _isFinalizing;

    // ---- delivery of snapshots (also guarded by _gate; the observer itself runs with NO lock held) ---------------------
    private readonly Queue<IReadOnlyList<ToolCall>> _pendingNotifications = new();
    private bool _pumping;
    private TaskCompletionSource? _pumpIdle;

    public CoreToolScheduler(CoreToolSchedulerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _config = options.Config ?? throw new ArgumentException("Config is required.", nameof(options));
        _registry = options.Registry ?? throw new ArgumentException("Registry is required.", nameof(options));
        _time = options.TimeProvider ?? TimeProvider.System;
        _retry = options.RetryTracker ?? new ValidationRetryTracker();
    }

    /// <summary>A consistent copy of the calls of the batch in flight (empty when idle).</summary>
    public IReadOnlyList<ToolCall> Snapshot()
    {
        lock (_gate)
        {
            return [.. _toolCalls];
        }
    }

    /// <summary>True while a batch is being scheduled, run or finalised (a new <c>ScheduleAsync</c> would queue).</summary>
    public bool IsBusy
    {
        get
        {
            lock (_gate)
            {
                return _isScheduling || _isFinalizing;
            }
        }
    }

    /// <summary>The number of batches waiting for the running one.</summary>
    public int QueuedBatchCount
    {
        get
        {
            lock (_gate)
            {
                return _requestQueue.Count;
            }
        }
    }

    // ---- the only mutator -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>setStatusInternal</c>: replaces the call at <paramref name="slot"/> with <paramref name="transition"/>'s result, unless the call is
    /// already terminal (success, error and cancelled are final: a late tool result, a second cancellation or an approval that arrives after an
    /// abort changes nothing). <paramref name="transition"/> runs under the lock and must be pure. A terminal transition releases the invocation
    /// and, on success, resets the tool's validation counters. Returns the new call, or <c>null</c> when nothing changed.
    /// </summary>
    private ToolCall? SetStatusInternal(int slot, Func<ToolCall, ToolCall?> transition)
    {
        ToolCall? applied;
        bool queued;
        lock (_gate)
        {
            if ((uint)slot >= (uint)_toolCalls.Count)
            {
                return null;
            }

            var current = _toolCalls[slot];
            if (current is CompletedToolCall)
            {
                return null;
            }

            applied = transition(current);
            if (applied is null)
            {
                return null;
            }

            _toolCalls[slot] = applied;
            queued = EnqueueSnapshotLocked();
        }

        if (applied is CompletedToolCall completed)
        {
            if (completed is SucceededToolCall)
            {
                // A successful execution resets the retry state of this tool only.
                _retry.ClearForTool(completed.Request.Name);
            }

            ReleaseInvocation(completed);
        }

        if (queued)
        {
            PumpNotifications();
        }

        return applied;
    }

    /// <summary>Queues a copy of the call list for the observer (inside <c>_gate</c>); false when there is no observer.</summary>
    private bool EnqueueSnapshotLocked()
    {
        if (_options.OnToolCallsUpdate is null)
        {
            return false;
        }

        _pendingNotifications.Enqueue([.. _toolCalls]);
        return true;
    }

    /// <summary>
    /// Delivers the queued snapshots to <see cref="CoreToolSchedulerOptions.OnToolCallsUpdate"/>, in order, with NO lock held. Only one thread
    /// delivers at a time: a caller that finds a delivery in progress (on another thread, or an outer frame of its own — an observer that
    /// causes a transition) returns at once and the delivering thread picks its snapshot up. A throwing observer is logged and ignored (it must
    /// not corrupt a tool run).
    /// </summary>
    private void PumpNotifications()
    {
        if (_options.OnToolCallsUpdate is not { } observer)
        {
            return;
        }

        while (true)
        {
            IReadOnlyList<ToolCall> snapshot;
            lock (_gate)
            {
                if (_pumping || _pendingNotifications.Count == 0)
                {
                    return;
                }

                _pumping = true;
                snapshot = _pendingNotifications.Dequeue();
            }

            try
            {
                observer(snapshot);
            }
            catch (Exception e)
            {
                Logger.Warn($"OnToolCallsUpdate observer failed: {e.Message}");
            }
            finally
            {
                TaskCompletionSource? idle = null;
                lock (_gate)
                {
                    _pumping = false;
                    if (_pendingNotifications.Count == 0)
                    {
                        idle = _pumpIdle;
                        _pumpIdle = null;
                    }
                }

                idle?.TrySetResult();
            }
        }
    }

    /// <summary>Completes when every snapshot queued so far was delivered (the thread that delivers them may be another one).</summary>
    private Task FlushNotificationsAsync()
    {
        PumpNotifications();
        lock (_gate)
        {
            if (_pendingNotifications.Count == 0 && !_pumping)
            {
                return Task.CompletedTask;
            }

            return (_pumpIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void ReleaseInvocation(CompletedToolCall completed)
    {
        if (completed.Invocation is not { } invocation)
        {
            return;
        }

        var release = ReleaseSafelyAsync(invocation);
        lock (_gate)
        {
            _invocationReleases.Add(release);
        }
    }

    private static async Task ReleaseSafelyAsync(IToolInvocation invocation)
    {
        try
        {
            await invocation.ReleaseAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger.Warn($"Tool invocation resource cleanup failed: {e.Message}");
        }
    }

    // ---- transitions (each is one SetStatusInternal) ---------------------------------------------------------------------

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private ToolCall? GetCall(int slot)
    {
        lock (_gate)
        {
            return (uint)slot < (uint)_toolCalls.Count ? _toolCalls[slot] : null;
        }
    }

    private long? DurationSince(long? startTime) => startTime is { } start ? Now() - start : null;

    private void SetOutcome(int slot, ToolConfirmationOutcome outcome) =>
        SetStatusInternal(slot, current => current with { Outcome = outcome });

    // The state machine: validating -> (scheduled | awaiting_approval | final); awaiting_approval -> (scheduled | final); scheduled -> (executing |
    // final); executing -> final. A transition from any other state is refused (null), so a call is never "scheduled" or "executed" twice or after
    // it was cancelled.
    private bool SetScheduled(int slot, ToolConfirmationOutcome outcome) =>
        SetStatusInternal(slot, current => current is ValidatingToolCall or AwaitingApprovalToolCall
            ? new ScheduledToolCall
            {
                Request = current.Request,
                Tool = current.Tool,
                Invocation = current.Invocation,
                StartTime = current.StartTime,
                Outcome = outcome,
            }
            : null) is not null;

    private bool SetAwaitingApproval(int slot, ToolCallConfirmationDetails details) =>
        SetStatusInternal(slot, current => current is ValidatingToolCall
            ? new AwaitingApprovalToolCall
            {
                Request = current.Request,
                Tool = current.Tool,
                Invocation = current.Invocation,
                StartTime = current.StartTime,
                Outcome = current.Outcome,
                ConfirmationDetails = details,
            }
            : null) is not null;

    private bool SetExecuting(int slot)
    {
        var now = Now();
        return SetStatusInternal(slot, current => current is ScheduledToolCall
            ? new ExecutingToolCall
            {
                Request = current.Request,
                Tool = current.Tool,
                Invocation = current.Invocation,
                StartTime = current.StartTime,
                Outcome = current.Outcome,
                ExecutionStartTime = now,
            }
            : null) is not null;
    }

    private void SetLiveOutput(int slot, ToolResultDisplay chunk) =>
        SetStatusInternal(slot, current => current is ExecutingToolCall executing ? executing with { LiveOutput = chunk } : null);

    private void SetSucceeded(int slot, ToolCallResponseInfo response)
    {
        var now = Now();
        SetStatusInternal(slot, current => new SucceededToolCall
        {
            Request = current.Request,
            Tool = current.Tool,
            Invocation = current.Invocation,
            StartTime = current.StartTime,
            Outcome = current.Outcome,
            Response = response,
            DurationMs = current.StartTime is { } start ? now - start : null,
        });
    }

    /// <summary>Marks the call as failed (internal so tests can force a transition and check that a final call refuses a second one).</summary>
    internal void SetErrored(int slot, ToolCallResponseInfo response)
    {
        var now = Now();
        SetStatusInternal(slot, current => new ErroredToolCall
        {
            Request = current.Request,
            Tool = current.Tool,
            Invocation = current.Invocation,
            StartTime = current.StartTime,
            Outcome = current.Outcome,
            Response = response,
            DurationMs = current.StartTime is { } start ? now - start : null,
        });
    }

    /// <summary>
    /// Cancels the call. The response keeps what the user would otherwise lose: the diff of an edit that was awaiting approval, the last live
    /// output of a call that was executing.
    /// </summary>
    internal void SetCancelled(int slot, ToolCallResponseInfo response)
    {
        var now = Now();
        SetStatusInternal(slot, current =>
        {
            var preserved = current switch
            {
                AwaitingApprovalToolCall { ConfirmationDetails: ToolEditConfirmationDetails edit } => new FileDiffDisplay(new FileDiff
                {
                    FileDiffText = edit.FileDiff,
                    FileName = edit.FileName,
                    FilePath = edit.FilePath,
                    OriginalContent = edit.OriginalContent,
                    NewContent = edit.NewContent,
                }),
                ExecutingToolCall { LiveOutput: { } live } => live,
                _ => (ToolResultDisplay?)null,
            };

            return new CancelledToolCall
            {
                Request = current.Request,
                Tool = current.Tool,
                Invocation = current.Invocation,
                StartTime = current.StartTime,
                Outcome = current.Outcome,
                Response = response with
                {
                    ExecutionStatus = response.ExecutionStatus ?? ToolExecutionStatus.NotStarted,
                    ResultDisplay = response.ResultDisplay ?? preserved,
                },
                DurationMs = current.StartTime is { } start ? now - start : null,
            };
        });
    }

    private void SetCancelled(int slot, string reason, ToolExecutionStatus executionStatus)
    {
        var current = GetCall(slot);
        if (current is null)
        {
            return;
        }

        SetCancelled(slot, SchedulerMessages.CreateCancelledResponse(current.Request, reason, executionStatus));
    }

    /// <summary>The call was cancelled while it waited for permission or approval, or just before it started.</summary>
    private bool CancelPreExecutionIfAborted(int slot, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        SetCancelled(slot, SchedulerMessages.CancelledByUser, ToolExecutionStatus.NotStarted);
        return true;
    }

    private static string CanonicalToolName(string name) => ToolNames.CanonicalToolName(name);
}
