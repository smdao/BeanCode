namespace BeanCode.Harness.Core.Chat;

/// <summary>The recovery user-turns injected after a cut response (<c>llm-chat.ts:930-959</c>); verbatim upstream text.</summary>
public static class RecoveryMessages
{
    /// <summary>
    /// The resume instruction shared by every recovery user turn, whatever cut the response short; only the lead-in
    /// sentence naming the cause differs.
    /// </summary>
    public const string ResumeInstruction =
        "Resume directly — no apology, no recap of what you were doing. Pick up "
        + "mid-thought if that is where the cut happened. Break remaining work into "
        + "smaller pieces.";

    /// <summary>Injected as a user turn when the output is truncated even after token escalation (<c>OUTPUT_RECOVERY_MESSAGE</c>).</summary>
    public const string OutputRecoveryMessage = "Output token limit hit. " + ResumeInstruction;

    /// <summary>
    /// The same recovery turn when the cause was a socket-level cut mid-stream rather than the token limit
    /// (<c>TRANSPORT_CONTINUATION_MESSAGE</c>, issue #7832).
    /// </summary>
    public const string TransportContinuationMessage = "The connection dropped mid-response. " + ResumeInstruction;

    // TODO(port): S-41 the <previous_response_suffix> tail (OUTPUT_RECOVERY_TAIL_CHARS = 1200) appended to recovery messages — skipped because it is an output-quality refinement; the message is sent without the tail
}
