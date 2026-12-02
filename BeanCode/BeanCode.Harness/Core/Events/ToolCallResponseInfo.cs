using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Events;

/// <summary>The outcome of a tool call as it goes back to the model (<c>core/turn.ts:261-289</c>).</summary>
public sealed record ToolCallResponseInfo
{
    public required string CallId { get; init; }

    public required IReadOnlyList<Part> ResponseParts { get; init; }

    public ToolResultDisplay? ResultDisplay { get; init; }

    public Exception? Error { get; init; }

    public ToolErrorType? ErrorType { get; init; }

    public ToolExecutionStatus? ExecutionStatus { get; init; }

    public int? ContentLength { get; init; }

    public IReadOnlyList<string>? PersistedOutputFiles { get; init; }

    public bool TerminateTurn { get; init; }

    /// <summary>
    /// Set only when the call was denied because it needed user approval and the session had no way to ask
    /// (non-interactive mode). Headless front ends use it to suggest an approval mode.
    /// </summary>
    public bool ApprovalRequired { get; init; }

    // TODO(port): S-82 ToolCallResponseInfo.modelOverride/visionBridgeNotice/artifacts/policyArtifacts/boundaryArtifact — skipped because skills, the vision bridge, artifacts and omni policy tools are not in Phase 1
}
