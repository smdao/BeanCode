namespace BeanCode.Harness.Core.Events;

/// <summary>
/// Provenance of a tool-call request (<c>core/turn.ts:172-193</c>). Set exclusively by in-process callers when
/// they construct the <see cref="ToolCallRequestInfo"/> - it is NEVER parsed from tool parameters, wire
/// protocols, JSON or model output, and NEVER inferred from <c>IsClientInitiated</c>. A missing origin fails
/// closed as <see cref="Model"/> (the least-privileged origin).
/// </summary>
/// <remarks>
/// Upstream's third kind, <c>fixed_policy</c> (omni; it bypasses the permission flow), is deliberately not
/// ported (plan S-07, D-24). The private-protected constructor keeps the set of origins closed.
/// </remarks>
public abstract record ToolExecutionOrigin
{
    public static readonly ToolExecutionOrigin Model = new ModelOrigin();

    public static readonly ToolExecutionOrigin Client = new ClientOrigin();

    private protected ToolExecutionOrigin()
    {
    }

    /// <summary>Wire/kind string: <c>model</c> or <c>client</c>.</summary>
    public abstract string Kind { get; }

    // TODO(port): S-07 ToolExecutionOrigin.fixed_policy — skipped because it is omni-only and bypasses the permission flow; do not port without an owner decision
    private sealed record ModelOrigin : ToolExecutionOrigin
    {
        public override string Kind => "model";
    }

    private sealed record ClientOrigin : ToolExecutionOrigin
    {
        public override string Kind => "client";
    }
}
