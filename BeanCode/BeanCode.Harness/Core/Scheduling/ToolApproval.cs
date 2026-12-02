using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Scheduling;

/// <summary>What the host is asked when a call needs approval.</summary>
public sealed record ToolApprovalRequest
{
    /// <summary>The call as the scheduler holds it (arguments cloned, origin normalised).</summary>
    public required ToolCallRequestInfo Request { get; init; }

    /// <summary>The canonical tool name.</summary>
    public required string ToolName { get; init; }

    /// <summary>
    /// What to show. <see cref="ToolCallConfirmationDetails.HideAlwaysAllow"/> is set when a permission rule or an explicit interaction
    /// requirement makes "always allow" meaningless. <see cref="ToolCallConfirmationDetails.OnConfirm"/> is a NO-OP here: the scheduler runs
    /// the tool's own callback itself, exactly once, after the answer arrives (plan A-11).
    /// </summary>
    public required ToolCallConfirmationDetails Details { get; init; }
}

/// <summary>The host's answer. Only <c>ProceedOnce</c>, <c>ProceedAlways</c> and <c>Cancel</c> are honoured; every other outcome is a cancel (plan A-11).</summary>
public sealed record ToolApprovalResponse(ToolConfirmationOutcome Outcome, ToolConfirmationPayload? Payload = null);

/// <summary>
/// Asks the person (or the embedding host) whether a call may run. The token is the batch's: it fires when the batch is cancelled while the
/// question is open. The scheduler never holds a lock while this runs, and a handler may call back into the scheduler (such a request
/// queues behind the running batch).
/// </summary>
public delegate ValueTask<ToolApprovalResponse> ApprovalHandler(ToolApprovalRequest request, CancellationToken cancellationToken);
