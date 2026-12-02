using BeanCode.Harness.Core.Permissions;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Scheduling;

/// <summary>
/// The wiring of a <see cref="CoreToolScheduler"/> (<c>CoreToolSchedulerOptions</c>, <c>core/coreToolScheduler.ts:1540-1635</c>, reduced to
/// what Phase 1 keeps). A record so <see cref="SchedulerToolExecutor"/> can derive per-batch options with <c>with</c>.
/// </summary>
/// <remarks>
/// Every callback runs OUTSIDE the scheduler's lock, on whichever thread caused it (a tool's thread, the caller's, a thread-pool thread):
/// they must be thread-safe and quick, and must not block waiting for the scheduler.
/// </remarks>
public sealed record CoreToolSchedulerOptions
{
    public required HarnessConfig Config { get; init; }

    public required IToolRegistry Registry { get; init; }

    /// <summary>The permission rules (L4). <c>null</c> means no rules: the tools' own permissions and the approval mode decide.</summary>
    public IPermissionManager? PermissionManager { get; init; }

    /// <summary>
    /// Asks whether a call may run when it needs approval. <c>null</c> means nobody can be asked: such a call is DENIED
    /// (<c>approvalRequired</c> on the response, plan A-12), like <see cref="HarnessConfig.Interactive"/> being false.
    /// </summary>
    public ApprovalHandler? ApprovalHandler { get; init; }

    /// <summary>Live output of a running call; <c>(callId, chunk)</c>.</summary>
    public OutputUpdateHandler? OutputUpdateHandler { get; init; }

    /// <summary>The state of every call after each change (a snapshot; never a live list).</summary>
    public Action<IReadOnlyList<ToolCall>>? OnToolCallsUpdate { get; init; }

    /// <summary>
    /// Runs exactly once per batch, when every call is final, with the calls in request order. <c>ScheduleAsync</c> completes after it
    /// returned; the scheduler counts as busy meanwhile, so a batch scheduled from inside it is queued.
    /// </summary>
    public Func<IReadOnlyList<CompletedToolCall>, Task>? OnAllToolCallsComplete { get; init; }

    /// <summary>
    /// Runs serially, in request order, right before each scheduled call is launched, so an owner can count or stop launches exactly. A
    /// concurrent batch asks for every call that fits in flight before launching any of them. Returning false (or throwing) cancels the call as
    /// <c>not_started</c>.
    /// </summary>
    public Func<ScheduledToolCall, bool>? BeforeToolLaunch { get; init; }

    /// <summary>The owner's execution allowlist: a tool it does not allow fails as execution-denied.</summary>
    public Func<string, bool>? IsToolExecutionAllowed { get; init; }

    /// <summary>
    /// The validation-failure counters. Omitted, the scheduler owns its own. <see cref="SchedulerToolExecutor"/> shares one between the
    /// schedulers of successive batches (DEV-C64).
    /// </summary>
    public ValidationRetryTracker? RetryTracker { get; init; }

    /// <summary>The clock for <c>StartTime</c>/<c>DurationMs</c> (default: the system clock).</summary>
    public TimeProvider? TimeProvider { get; init; }

    // TODO(port): S-60 PreToolUse/PostToolUse/PostToolUseFailure/PermissionRequest/PostToolBatch hooks (messageBus) — skipped because hooks are Phase 2
    // TODO(port): S-61 tool_call bridge, deferred tools, MCP identities and refuseToolCall — skipped because MCP and deferred tools are Phase 2
    // TODO(port): S-69 isTrustedTool, modToolCheck, readOnlyRefusalMessage, hasSkillTool, shouldObserveProducer and teammate gating — skipped because mods, skills and teammates are non-goals
}
