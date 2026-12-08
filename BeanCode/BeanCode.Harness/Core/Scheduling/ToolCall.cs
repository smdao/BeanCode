using System.Text.Json.Serialization;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Scheduling;

/// <summary>Status of a tool call as the scheduler tracks it; wire strings verbatim (<c>coreToolScheduler.ts:732</c>).</summary>
public enum ToolCallStatus
{
    [JsonStringEnumMemberName("validating")] Validating,
    [JsonStringEnumMemberName("scheduled")] Scheduled,
    [JsonStringEnumMemberName("awaiting_approval")] AwaitingApproval,
    [JsonStringEnumMemberName("executing")] Executing,
    [JsonStringEnumMemberName("success")] Success,
    [JsonStringEnumMemberName("error")] Error,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
}

public static class ToolCallStatuses
{
    public static string ToWire(this ToolCallStatus status) => status switch
    {
        ToolCallStatus.Validating => "validating",
        ToolCallStatus.Scheduled => "scheduled",
        ToolCallStatus.AwaitingApproval => "awaiting_approval",
        ToolCallStatus.Executing => "executing",
        ToolCallStatus.Success => "success",
        ToolCallStatus.Error => "error",
        ToolCallStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };
}

/// <summary>
/// The scheduler's view of one call (<c>ToolCall</c>, <c>coreToolScheduler.ts:627-746</c>) as an abstract
/// record family. The scheduler replaces entries with <c>with</c> copies; records are never mutated in place.
/// <see cref="Tool"/> and <see cref="Invocation"/> are always set for the statuses that carry them upstream
/// (validating, scheduled, awaiting approval, executing, success) and optional for error/cancelled.
/// </summary>
public abstract record ToolCall
{
    public required ToolCallRequestInfo Request { get; init; }

    public IDeclarativeTool? Tool { get; init; }

    public IToolInvocation? Invocation { get; init; }

    /// <summary>When the call first became known to the scheduler (epoch ms).</summary>
    public long? StartTime { get; init; }

    public ToolConfirmationOutcome? Outcome { get; init; }

    public abstract ToolCallStatus Status { get; }
}

public sealed record ValidatingToolCall : ToolCall
{
    public override ToolCallStatus Status => ToolCallStatus.Validating;
}

public sealed record ScheduledToolCall : ToolCall
{
    public override ToolCallStatus Status => ToolCallStatus.Scheduled;
}

public sealed record AwaitingApprovalToolCall : ToolCall
{
    public override ToolCallStatus Status => ToolCallStatus.AwaitingApproval;

    public required ToolCallConfirmationDetails ConfirmationDetails { get; init; }
}

public sealed record ExecutingToolCall : ToolCall
{
    public override ToolCallStatus Status => ToolCallStatus.Executing;

    public ToolResultDisplay? LiveOutput { get; init; }

    /// <summary>When the tool actually began executing, after any approval/scheduling wait (epoch ms).</summary>
    public long? ExecutionStartTime { get; init; }

    public int? Pid { get; init; }
    // TODO(port): S-37 ExecutingToolCall.promoteAbortController — skipped because promote-to-background shell execution is Phase 3
}

/// <summary>A call that reached a terminal status: <see cref="SucceededToolCall"/>, <see cref="ErroredToolCall"/> or <see cref="CancelledToolCall"/>.</summary>
public abstract record CompletedToolCall : ToolCall
{
    public required ToolCallResponseInfo Response { get; init; }

    public long? DurationMs { get; init; }
}

public sealed record SucceededToolCall : CompletedToolCall
{
    public override ToolCallStatus Status => ToolCallStatus.Success;
}

public sealed record ErroredToolCall : CompletedToolCall
{
    public override ToolCallStatus Status => ToolCallStatus.Error;
}

public sealed record CancelledToolCall : CompletedToolCall
{
    public override ToolCallStatus Status => ToolCallStatus.Cancelled;
}
