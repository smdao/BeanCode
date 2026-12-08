using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Scheduling;

/// <summary>
/// Every model-facing string of the scheduler, verbatim (plan Appendix C: <c>core/coreToolScheduler.ts:296-330, 480-552, 1197-1313</c> and the
/// permission messages of <c>:3441-3475, 4453-4461, 4513-4518</c>), and the two response builders (<c>createErrorResponse</c>,
/// <c>createCancelledResponse</c>). The <c>⚠</c> of the retry-loop directives is part of the prompt text on purpose.
/// </summary>
public static class SchedulerMessages
{
    /// <summary>The number of identical validation failures after which a directive is appended (<c>VALIDATION_RETRY_LOOP_THRESHOLD</c>).</summary>
    public const int ValidationRetryLoopThreshold = 3;

    /// <summary>
    /// The gap between the persistence gate and a tool's own truncation threshold (<c>GATE_HEADROOM</c>): tools that self-truncate add headers,
    /// and the headroom must exceed the stub size (about 2.3K) to avoid cascading re-persistence.
    /// </summary>
    public const int GateHeadroom = 3000;

    /// <summary>
    /// Tools whose output bypasses the persistence gate (<c>GATE_EXEMPT_TOOLS</c>): they page or cap themselves, and the gate runs before
    /// per-tool limits, so each needs an explicit exemption.
    /// </summary>
    public static IReadOnlySet<string> GateExemptTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        ToolNames.EXEC,
        ToolNames.READ_FILE,
        ToolNames.READ_MCP_RESOURCE,
        ToolNames.ENTER_PLAN_MODE,
        ToolNames.SEARCH_MEMORY,
        ToolNames.TOOL_SEARCH,
    };

    // ---- cancellation ------------------------------------------------------------------------------------------------------

    /// <summary>A call whose token was cancelled before it ran (during validation or just before it started).</summary>
    public const string CancelledBeforeExecution = "Tool call cancelled before execution.";

    /// <summary>A call whose token was cancelled while it waited for permission or approval.</summary>
    public const string CancelledByUser = "Tool call cancelled by user.";

    /// <summary>The default message of a refused approval.</summary>
    public const string UserDidNotAllow = "User did not allow tool call";

    /// <summary>A call the owner's launch gate refused (<c>beforeToolLaunch</c>).</summary>
    public const string NotStarted = "Tool call was not started.";

    /// <summary>The rejection of a queued request whose token fired.</summary>
    public const string CancelledWhileInQueue = "Tool call cancelled while in queue.";

    /// <summary>
    /// The cancellation notice depends on whether the tool's work finished: claiming "already completed" for an interrupted tool makes the model
    /// skip work that never happened, the converse makes it redo work whose effects landed. Both carry a stop directive (#10170).
    /// </summary>
    public const string ToolCancelledBeforeCompletion =
        "User intentionally cancelled this tool call. Stop and await further instructions; do not retry or work around it.";

    public const string ToolCancelledAfterCompletion =
        "The tool had already completed; its output was discarded. User intentionally cancelled. Stop and await further instructions; do not retry.";

    // ---- truncation / incomplete arguments --------------------------------------------------------------------------------

    public const string TruncationParamGuidance =
        "Note: Your previous response was truncated due to max_tokens limit, "
        + "which caused incomplete tool call parameters. "
        + "Please retry the tool call with complete parameters. "
        + "If the content is too large for a single response, "
        + "you MUST split it into smaller parts: "
        + "first write_file with a skeleton/partial content, "
        + "then use edit to add the remaining sections incrementally.";

    public const string TruncationEditRejection =
        "Your previous response was truncated due to max_tokens limit, "
        + "which produced incomplete file content. "
        + "The tool call has been rejected to prevent writing "
        + "truncated content to the file. "
        + "You MUST split the content into smaller parts: "
        + "first write_file with a skeleton/partial content, "
        + "then use edit to add the remaining sections incrementally. "
        + "Do NOT retry with the same large content.";

    /// <summary>Validation-failure note when the output limit was NOT the cause (upstream issue 12970).</summary>
    public const string IncompleteArgsParamGuidance =
        "Note: This tool call's arguments arrived incomplete, but the response did "
        + "not come close to the max_tokens limit, so this was malformed generation "
        + "rather than truncation. Retrying the same call unchanged will fail the same "
        + "way. Issue one tool call per turn and send schema-valid parameters — in "
        + "particular, do not nest one call's argument object inside another's.";

    /// <summary>Edit rejection when the output limit was NOT the cause.</summary>
    public const string IncompleteArgsEditRejection =
        "This tool call's arguments arrived incomplete, so the file content would "
        + "have been partial. The response did not come close to the max_tokens limit, "
        + "so this was malformed generation rather than truncation. The tool call has "
        + "been rejected to prevent writing incomplete content to the file. Re-issue "
        + "it as the only tool call this turn with the full content, or write a "
        + "skeleton first and add the rest with incremental edits. "
        + "Do NOT retry unchanged.";

    // ---- shell variants (A-31, closes OQ-22; no upstream counterpart: upstream guards edit only) -------------------------------------
    // A shell command cut by the output limit, or repaired by JsonRepair, may be a prefix that means something else ("rm -rf /tmp/build/cache" cut
    // to "rm -rf /tmp/bu"). The call never reaches the permission flow or the executor; the model is asked to resend the COMPLETE command. These
    // texts are this port's own (not copied from upstream), so they are free to talk about commands rather than file content.

    /// <summary>Shell-command rejection when the output limit cut the arguments.</summary>
    public const string TruncationShellRejection =
        "Your previous response was truncated due to max_tokens limit, "
        + "which produced an incomplete shell command. "
        + "The tool call has been rejected because running a partial command "
        + "could do something other than what you intended. "
        + "Resend the complete command in a single call. "
        + "If the command is too long, split it into several smaller commands. "
        + "Do NOT retry with the same long command.";

    /// <summary>Shell-command rejection when the output limit was NOT the cause.</summary>
    public const string IncompleteArgsShellRejection =
        "This tool call's arguments arrived incomplete, so the shell command might have been partial. "
        + "The response did not come close to the max_tokens limit, "
        + "so this was malformed generation rather than truncation. "
        + "The tool call has been rejected because running an incomplete command "
        + "could do something other than what you intended. "
        + "Re-issue it as the only tool call this turn with the complete command. "
        + "Do NOT retry unchanged.";

    // ---- retry-loop directives ---------------------------------------------------------------------------------------------

    /// <summary>Appended when a tool call repeatedly fails validation.</summary>
    public const string RetryLoopStopDirective =
        "\n\n⚠ RETRY LOOP DETECTED: This tool call has failed validation multiple times with the same error. "
        + "STOP retrying the same approach. Re-examine the tool schema and parameter requirements, then try a "
        + "fundamentally different approach. If you cannot resolve the validation error, explain the issue to the user "
        + "instead of retrying.";

    /// <summary>Appended when a truncated file-modifying call repeats.</summary>
    public const string TruncationRetryLoopDirective =
        "\n\n⚠ RETRY LOOP DETECTED: The same truncated file write has been rejected multiple times. "
        + "STOP resending the same large content. Either split it into smaller write_file + incremental edit calls, "
        + "or explain to the user that the content is too large to write safely in one call.";

    /// <summary>Appended when an incomplete-args file-modifying call repeats.</summary>
    public const string IncompleteArgsRetryLoopDirective =
        "\n\n⚠ RETRY LOOP DETECTED: The same incomplete file write has been rejected multiple times. "
        + "STOP resending the entire content in a single call. Write a skeleton first and fill in the rest with "
        + "incremental edit calls, or explain to the user why the content cannot be written safely.";

    /// <summary>Appended when a truncated shell command repeats (A-31).</summary>
    public const string TruncationShellRetryLoopDirective =
        "\n\n⚠ RETRY LOOP DETECTED: The same truncated shell command has been rejected multiple times. "
        + "STOP resending the same long command. Either split it into several smaller commands, "
        + "or explain to the user that the command is too long to run safely in one call.";

    /// <summary>Appended when an incomplete-args shell command repeats (A-31).</summary>
    public const string IncompleteArgsShellRetryLoopDirective =
        "\n\n⚠ RETRY LOOP DETECTED: The same incomplete shell command has been rejected multiple times. "
        + "STOP resending it unchanged. Send one complete, schema-valid command per call, "
        + "or explain to the user why the command cannot be run safely.";

    // ---- permission ----------------------------------------------------------------------------------------------------------

    /// <summary>Plan mode blocked a call that needs approval and is not read-only (the non-teammate variant: no <c>exit_plan_mode</c> exists here).</summary>
    public static string PlanModeBlocked(string toolName) =>
        $"Tool blocked by plan mode: \"{toolName}\" is not a read-only tool. "
        + "Only read-only tools (read_file, grep_search, glob, "
        + "web_fetch, etc.) are allowed in plan mode."
        + " Do NOT retry this tool. "
        + "Pivot to read-only alternatives to gather equivalent information, then present your plan directly to the caller.";

    public const string PlanModeBlockedDisplay = "Plan mode blocked a non-read-only tool call.";

    /// <summary>The whole tool is denied by a rule (<c>isToolEnabled</c> false).</summary>
    public static string ToolPermissionDeclined(string toolName, string? matchingRule) =>
        matchingRule is null
            ? $"Bean Code requires permission to use \"{toolName}\", but that permission was declined."
            : $"Bean Code requires permission to use \"{toolName}\", but that permission was declined. Matching deny rule: \"{matchingRule}\".";

    /// <summary>Nobody can be asked: the call needed approval and the session is non-interactive.</summary>
    public static string NonInteractiveDenied(string toolName) =>
        $"Bean Code requires permission to use \"{toolName}\", but that permission was declined (non-interactive mode cannot prompt for confirmation).";

    /// <summary>The host's execution allowlist refused the tool.</summary>
    public static string NotPermittedByToolPolicy(string toolName) =>
        $"Tool \"{toolName}\" is not permitted by this agent's tool policy (execution allowlist or disallowedTools blocklist).";

    /// <summary>The model-facing "something is wrong" fallback when a deny carries no message (<c>Tool "X" is denied.</c>).</summary>
    public static string ToolDenied(string toolName) => $"Tool \"{toolName}\" is denied.";

    // ---- responses -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>createErrorResponse</c>: the model sees <c>{ error: message }</c> under the request's own tool name; the user-facing display is
    /// <paramref name="resultDisplay"/> or, by default, the message.
    /// </summary>
    public static ToolCallResponseInfo CreateErrorResponse(
        ToolCallRequestInfo request,
        Exception error,
        ToolErrorType errorType,
        ToolExecutionStatus executionStatus,
        ToolResultDisplay? resultDisplay = null,
        IReadOnlyList<string>? persistedOutputFiles = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(error);

        var message = error.Message;
        return new ToolCallResponseInfo
        {
            CallId = request.CallId,
            Error = error,
            ResponseParts = [FunctionResponsePart(request, new JsonObject { ["error"] = message })],
            ResultDisplay = resultDisplay ?? new TextDisplay(message),
            ErrorType = errorType,
            ExecutionStatus = executionStatus,
            ContentLength = message.Length,
            PersistedOutputFiles = persistedOutputFiles,
        };
    }

    /// <summary>
    /// <c>createCancelledResponse</c>: <c>[Operation Cancelled] Reason: …</c>, no error and no error type (a cancel is not a failure).
    /// <paramref name="detail"/> is what an interrupted producer reported about how far it got; it follows the reason after a blank line.
    /// </summary>
    public static ToolCallResponseInfo CreateCancelledResponse(
        ToolCallRequestInfo request,
        string reason,
        ToolExecutionStatus executionStatus,
        IReadOnlyList<string>? persistedOutputFiles = null,
        string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(reason);

        var errorDetail = string.IsNullOrWhiteSpace(detail) ? string.Empty : $"\n\n{detail}";
        var message = $"[Operation Cancelled] Reason: {reason}{errorDetail}";
        return new ToolCallResponseInfo
        {
            CallId = request.CallId,
            ResponseParts = [FunctionResponsePart(request, new JsonObject { ["error"] = message })],
            ResultDisplay = null,
            Error = null,
            ErrorType = null,
            ExecutionStatus = executionStatus,
            ContentLength = message.Length,
            PersistedOutputFiles = persistedOutputFiles,
        };
    }

    private static Part FunctionResponsePart(ToolCallRequestInfo request, JsonObject response) => new()
    {
        FunctionResponse = new FunctionResponse { Id = request.CallId, Name = request.Name, Response = response },
    };
}
