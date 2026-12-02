using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Permissions;

/// <summary>The result of <see cref="PermissionFlow.EvaluatePermissionFlowAsync"/> (<c>PermissionFlowResult</c>).</summary>
/// <param name="DefaultPermission">The tool's intrinsic L3 permission before the rules.</param>
/// <param name="FinalPermission">After L3→L4; <c>Ask</c> when the invocation requires user interaction (unless denied).</param>
/// <param name="PmForcedAsk">An explicit ask rule decided: hide "always allow".</param>
/// <param name="DenyMessage">Set only when <paramref name="FinalPermission"/> is <c>Deny</c>.</param>
/// <param name="PmCtx">The rule-matching context that was evaluated.</param>
/// <param name="RequiresUserInteraction">Automatic approval paths (rules, YOLO, AUTO_EDIT) must be bypassed for this invocation.</param>
public sealed record PermissionFlowResult(
    PermissionDecision DefaultPermission,
    PermissionDecision FinalPermission,
    bool PmForcedAsk,
    string? DenyMessage,
    PermissionCheckContext PmCtx,
    bool RequiresUserInteraction);

/// <summary>
/// The shared permission flow (<c>core/permissionFlow.ts</c>): L3 the tool's intrinsic permission, L4 the permission rules; the L5 overrides of the approval
/// mode live in <see cref="NeedsConfirmation"/>, <see cref="IsPlanModeBlocked"/> and <see cref="IsAutoEditApproved"/> (the last two need the confirmation
/// details). Security semantics, pinned by tests: <b>deny always wins</b> (an L3 deny skips the rules, a rule deny is never lifted by a mode);
/// <c>requiresUserInteraction</c> is checked BEFORE the YOLO override and cannot be bypassed by rules or modes; YOLO auto-approves everything except
/// <c>ask_user_question</c>; <see cref="ApprovalMode.Auto"/> behaves exactly like <see cref="ApprovalMode.Default"/> (plan A-09: there is no classifier).
/// </summary>
public static class PermissionFlow
{
    /// <summary>
    /// Executes the L3→L4 flow. The rules are matched against <c>invocation.GetPermissionMatchParams()</c> when it returns one (derived values replace the
    /// model-supplied parameters), evaluated AFTER the intrinsic permission is known because some tools compute them while deciding it.
    /// </summary>
    public static async Task<PermissionFlowResult> EvaluatePermissionFlowAsync(
        IPermissionManager? pm,
        string targetDir,
        IToolInvocation invocation,
        string toolName,
        JsonObject toolParams,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(toolParams);

        // L3: the tool's default permission
        var defaultPermission = await invocation.GetDefaultPermissionAsync(cancellationToken).ConfigureAwait(false);

        // L4: PermissionManager override
        var pmCtx = PermissionHelpers.BuildPermissionCheckContext(
            toolName,
            invocation.GetPermissionMatchParams() ?? toolParams,
            targetDir,
            invocation.PermissionAliases);
        var (finalPermission, pmForcedAsk) = await PermissionHelpers.EvaluatePermissionRulesAsync(pm, defaultPermission, pmCtx).ConfigureAwait(false);

        var requiresUserInteraction = invocation.RequiresUserInteraction();
        var effectivePermission = requiresUserInteraction && finalPermission != PermissionDecision.Deny ? PermissionDecision.Ask : finalPermission;

        string? denyMessage = null;
        if (finalPermission == PermissionDecision.Deny)
        {
            if (defaultPermission == PermissionDecision.Deny)
            {
                denyMessage = $"Tool \"{toolName}\" is denied: the tool's default permission is 'deny'.";
            }
            else
            {
                var matchingRule = pm?.FindMatchingDenyRule(pmCtx);
                var ruleInfo = matchingRule is null ? string.Empty : $" Matching deny rule: \"{matchingRule}\".";

                // A specifier-scoped deny (`Bash(npm view *)`) blocks only this invocation, not the whole tool: say so, so the model does not abandon the
                // tool (issue #11405). Tool-wide catch-alls (`Bash(*)`, `Read(//**)`, `WebFetch(*)`) must NOT get this reassurance.
                var stillPermitted = matchingRule is not null && !IsToolWideDenyRule(matchingRule) ? " Other uses of this tool are still permitted." : string.Empty;
                denyMessage = $"This \"{toolName}\" invocation was denied by permission rules.{ruleInfo}{stillPermitted}";
            }
        }

        return new PermissionFlowResult(defaultPermission, effectivePermission, pmForcedAsk, denyMessage, pmCtx, requiresUserInteraction);
    }

    /// <summary>
    /// Whether a raw deny rule blocks the tool as a whole: the bare tool name, an empty specifier, the command/domain catch-all <c>*</c>, or the
    /// filesystem-root path catch-all <c>//**</c>. A rule that is only parameter matchers (<c>Agent(model:opus)</c>) is still scoped.
    /// </summary>
    internal static bool IsToolWideDenyRule(string raw)
    {
        var rule = RuleParser.ParseRule(raw);
        if (string.IsNullOrEmpty(rule.Specifier))
        {
            return rule.ToolParamMatchers is not { Count: > 0 };
        }

        if (rule.SpecifierKind == SpecifierKind.Path)
        {
            return rule.Specifier == "//**";
        }

        return rule.Specifier == "*";
    }

    /// <summary>
    /// Whether the tool needs user confirmation given the final permission and the approval mode (the L5 YOLO override). A deny never asks;
    /// <paramref name="requiresUserInteraction"/> asks BEFORE the YOLO check (nothing automatic satisfies it); YOLO auto-approves everything except
    /// <c>ask_user_question</c>; otherwise <c>ask</c> and <c>default</c> ask. Plan mode and AUTO_EDIT need the confirmation details and are handled by the caller.
    /// </summary>
    public static bool NeedsConfirmation(PermissionDecision finalPermission, ApprovalMode approvalMode, string toolName, bool requiresUserInteraction = false)
    {
        if (finalPermission == PermissionDecision.Deny)
        {
            return false;
        }

        if (requiresUserInteraction)
        {
            return true;
        }

        var isAskUserQuestionTool = toolName == ToolNames.ASK_USER_QUESTION;

        // YOLO mode auto-approves everything except ask_user_question
        if (approvalMode == ApprovalMode.Yolo && !isAskUserQuestionTool)
        {
            return false;
        }

        return finalPermission is PermissionDecision.Ask or PermissionDecision.Default;
    }

    /// <summary>An <c>allow</c> that must still be confirmed manually (a protected allow-rule fallback) becomes <c>ask</c>; everything else is unchanged.</summary>
    public static PermissionDecision GetEffectivePermissionForConfirmation(PermissionDecision finalPermission, bool forceConfirmationForAllow) =>
        forceConfirmationForAllow && finalPermission == PermissionDecision.Allow ? PermissionDecision.Ask : finalPermission;

    /// <summary>
    /// Whether plan mode blocks the tool: in plan mode everything except the plan tools and <c>info</c> confirmations is blocked. Call it AFTER getting the
    /// confirmation details (it needs their type).
    /// </summary>
    public static bool IsPlanModeBlocked(
        bool isPlanMode,
        bool isExitPlanModeTool,
        bool isAskUserQuestionTool,
        ToolCallConfirmationDetails? confirmationDetails,
        bool isEnterPlanModeTool = false) =>
        isPlanMode
        && !isExitPlanModeTool
        && !isAskUserQuestionTool
        && !isEnterPlanModeTool
        && confirmationDetails?.Type != "info";

    /// <summary>
    /// Whether AUTO_EDIT mode auto-approves the tool: only <c>edit</c> and <c>info</c> confirmations. The scheduler additionally requires an edit target inside
    /// the workspace (plan A-10) and never applies this to an invocation that requires user interaction. Call it AFTER getting the confirmation details.
    /// </summary>
    public static bool IsAutoEditApproved(ApprovalMode approvalMode, ToolCallConfirmationDetails? confirmationDetails) =>
        approvalMode == ApprovalMode.AutoEdit && confirmationDetails?.Type is "edit" or "info";
}
