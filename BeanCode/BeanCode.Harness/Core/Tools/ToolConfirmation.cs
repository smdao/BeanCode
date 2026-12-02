using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Tools;

/// <summary>User or host decision on a confirmation (<c>tools/tools.ts:1318-1335</c>); wire strings verbatim.</summary>
public enum ToolConfirmationOutcome
{
    [JsonStringEnumMemberName("proceed_once")] ProceedOnce,
    /// <summary>Approve this call once and change the runtime session to Default mode.</summary>
    [JsonStringEnumMemberName("proceed_once_and_switch_to_default")] ProceedOnceAndSwitchToDefault,
    [JsonStringEnumMemberName("proceed_always")] ProceedAlways,
    [JsonStringEnumMemberName("proceed_always_server")] ProceedAlwaysServer,
    [JsonStringEnumMemberName("proceed_always_tool")] ProceedAlwaysTool,
    /// <summary>Persist the permission rule to the project settings (workspace scope).</summary>
    [JsonStringEnumMemberName("proceed_always_project")] ProceedAlwaysProject,
    /// <summary>Persist the permission rule to the user settings (user scope).</summary>
    [JsonStringEnumMemberName("proceed_always_user")] ProceedAlwaysUser,
    [JsonStringEnumMemberName("modify_with_editor")] ModifyWithEditor,
    /// <summary>Restore the approval mode that was active before entering plan mode.</summary>
    [JsonStringEnumMemberName("restore_previous")] RestorePrevious,
    [JsonStringEnumMemberName("cancel")] Cancel,
}

/// <summary>Extra data that travels with a confirmation outcome (<c>ToolConfirmationPayload</c>).</summary>
public sealed record ToolConfirmationPayload
{
    /// <summary>Replacement content for modifiable tools in the inline modify flow.</summary>
    public string? NewContent { get; init; }

    /// <summary>Custom cancellation message when the outcome is <see cref="ToolConfirmationOutcome.Cancel"/>.</summary>
    public string? CancelMessage { get; init; }

    /// <summary>Permission rules to persist when the user selects an "always" outcome.</summary>
    public IReadOnlyList<string>? PermissionRules { get; init; }
    // TODO(port): S-17 ToolConfirmationPayload.expectedPlanExecutionMode/answers — skipped because plan mode and ask_user_question do not exist in Phase 1
    // TODO(port): S-71 ToolConfirmationPayload.updatedInput — skipped because host-supplied replacement tool arguments belong to the stream-json host protocol
}

/// <summary>Details the host needs to ask for approval (<c>ToolCallConfirmationDetails</c>).</summary>
public abstract record ToolCallConfirmationDetails
{
    /// <summary>Wire discriminator: <c>edit</c>, <c>exec</c> or <c>info</c>.</summary>
    public abstract string Type { get; }

    public required string Title { get; init; }

    /// <summary>Runs when the user (or host) answers; may switch the approval mode (edit/write: AUTO_EDIT).</summary>
    public required Func<ToolConfirmationOutcome, ToolConfirmationPayload?, Task> OnConfirm { get; init; }

    /// <summary>
    /// When true the UI must not offer "always allow" options: an explicit interaction or a PermissionManager
    /// <c>ask</c> rule cannot be replaced by a persisted allow rule.
    /// </summary>
    public bool HideAlwaysAllow { get; init; }

    // TODO(port): S-17 confirmation details for mcp / plan / ask_user_question — skipped because no such tools exist in Phase 1
    // TODO(port): S-64 ToolCallConfirmationDetails.autoModeFallback — skipped because the auto-mode classifier is not ported
}

public sealed record ToolEditConfirmationDetails : ToolCallConfirmationDetails
{
    public override string Type => "edit";

    public required string FileName { get; init; }

    public required string FilePath { get; init; }

    public required string FileDiff { get; init; }

    public string? OriginalContent { get; init; }

    public required string NewContent { get; init; }

    public bool IsModifying { get; init; }

    public bool HideModify { get; init; }

    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record ToolExecuteConfirmationDetails : ToolCallConfirmationDetails
{
    public override string Type => "exec";

    public required string Command { get; init; }

    public required string RootCommand { get; init; }

    public string? ApprovalText { get; init; }

    public IReadOnlyList<string>? PermissionRules { get; init; }

    /// <summary>Informational warnings shown beside the command, such as shell command substitution.</summary>
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record ToolInfoConfirmationDetails : ToolCallConfirmationDetails
{
    public override string Type => "info";

    public required string Prompt { get; init; }

    public bool RenderPromptAsPlainText { get; init; }

    public IReadOnlyList<string>? Urls { get; init; }

    public IReadOnlyList<string>? PermissionRules { get; init; }
}
