namespace BeanCode.Harness.Core.Tools;

public sealed record ToolResultError(string Message, ToolErrorType? Type = null);

/// <summary>The outcome of one tool execution (<c>ToolResult</c>, <c>tools/tools.ts:589-689</c>).</summary>
public sealed record ToolResult
{
    /// <summary>Content meant to be included in LLM history: the factual outcome of the execution.</summary>
    public required PartListUnion LlmContent { get; init; }

    /// <summary>User-facing summary or visualisation of the result.</summary>
    public required ToolResultDisplay ReturnDisplay { get; init; }

    /// <summary>When present the call is a failure.</summary>
    public ToolResultError? Error { get; init; }

    /// <summary>
    /// The producer already sized <see cref="LlmContent"/> against its own character budget, whether or not
    /// anything was cut: the scheduler's generic single-result gate stands down for a marked body.
    /// </summary>
    public bool OutputBudgetApplied { get; init; }

    /// <summary>
    /// <c>null</c> means no persistence decision was made; an empty list means a decision was made but no
    /// reusable artifact exists; otherwise the paths of the persisted full output.
    /// </summary>
    public IReadOnlyList<string>? PersistedOutputFiles { get; init; }

    /// <summary>Ends the current turn after recording this successful result.</summary>
    public bool TerminateTurn { get; init; }

    /// <summary>
    /// Set by a producer that knows its own work was cut short but reports that outcome as an ordinary result instead of throwing (the shell
    /// tool on a user cancel). When the batch was cancelled, the scheduler then tells the model the call was interrupted rather than completed
    /// (<c>interruptedBeforeCompletion</c>, <c>tools/tools.ts:637</c>).
    /// </summary>
    public bool InterruptedBeforeCompletion { get; init; }
    // TODO(port): S-80 ToolResult.rawOutputSize/truncatedByProducer/artifacts/resultFilePaths/collectedFilePaths/recoveryText/modelOverride — skipped because artifacts, path activation, skills and output-size accounting are not in Phase 1
}
