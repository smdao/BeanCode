using System.Text.Json.Nodes;

namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// A validated, ready-to-execute tool call (<c>ToolInvocation</c>, <c>tools/tools.ts:23-119</c>), created by
/// <see cref="IDeclarativeTool.Build"/>. Parameters are a <see cref="JsonObject"/> (plan A-18); a concrete tool
/// reads them into its own typed record.
/// </summary>
public interface IToolInvocation
{
    /// <summary>The validated parameters for this specific invocation.</summary>
    JsonObject Params { get; }

    /// <summary>Historical names accepted only when evaluating persisted permissions.</summary>
    IReadOnlyList<string> PermissionAliases => [];

    /// <summary>A pre-execution description of the tool operation (markdown).</summary>
    string GetDescription();

    /// <summary>The file system paths the tool will affect.</summary>
    IReadOnlyList<ToolLocation> ToolLocations();

    /// <summary>
    /// The tool's intrinsic permission for this invocation, based solely on its own parameters (L3):
    /// <c>allow</c> inherently safe, <c>ask</c> may have side effects, <c>deny</c> security violation.
    /// The scheduler may override it with PermissionManager rules at L4.
    /// </summary>
    Task<PermissionDecision> GetDefaultPermissionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether this invocation must be approved through an explicit host/user interaction. Permission rules
    /// and automatic approval modes cannot satisfy this requirement.
    /// </summary>
    bool RequiresUserInteraction() => false;

    /// <summary>
    /// Parameters that permission rules match against when they differ from <see cref="Params"/>; called after
    /// <see cref="GetDefaultPermissionAsync"/> resolves. A derived key must overwrite any model-supplied value.
    /// </summary>
    JsonObject? GetPermissionMatchParams() => null;

    /// <summary>
    /// Whether a host-level allow decision may be confirmed without forwarding an interaction payload.
    /// </summary>
    bool CanAutoApproveOnAllow() => true;

    /// <summary>
    /// Builds the confirmation dialog details. Only called when the final permission decision is
    /// <c>ask</c> and the user needs to be prompted.
    /// </summary>
    Task<ToolCallConfirmationDetails> GetConfirmationDetailsAsync(CancellationToken cancellationToken);

    /// <summary>Executes the tool with the validated parameters.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <param name="updateOutput">Optional callback to stream output.</param>
    // TODO(port): S-37 ExecuteAsync shellExecutionConfig parameter — skipped because PTY/ANSI shell execution is out of scope
    Task<ToolResult> ExecuteAsync(CancellationToken cancellationToken, Action<ToolResultDisplay>? updateOutput = null);

    /// <summary>Releases prepared resources when the scheduler finalizes the call.</summary>
    Task ReleaseAsync() => Task.CompletedTask;

    // TODO(port): S-61 IToolInvocation.mcpIdentity — skipped because MCP tools are Phase 2
}
