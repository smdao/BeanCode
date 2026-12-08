using System.Text.Json.Nodes;

namespace BeanCode.Harness.Core.Tools;

/// <summary>A convenience base class for <see cref="IToolInvocation"/> (<c>tools/tools.ts:124-183</c>).</summary>
public abstract class BaseToolInvocation(JsonObject parameters) : IToolInvocation
{
    public JsonObject Params { get; } = parameters;

    public abstract string GetDescription();

    public virtual IReadOnlyList<ToolLocation> ToolLocations() => [];

    /// <summary>Default: read-only tools return <c>allow</c>. Override for tools with side effects.</summary>
    public virtual Task<PermissionDecision> GetDefaultPermissionAsync(CancellationToken cancellationToken) =>
        Task.FromResult(PermissionDecision.Allow);

    public virtual bool RequiresUserInteraction() => false;

    public virtual bool CanAutoApproveOnAllow() => true;

    public virtual JsonObject? GetPermissionMatchParams() => null;

    /// <summary>
    /// Default fallback: a generic <c>info</c> confirmation using <see cref="GetDescription"/>, so that tools
    /// whose default permission is <c>allow</c> can still be prompted when PermissionManager rules override the
    /// decision to <c>ask</c> at L4. Tools with richer confirmation UIs override this.
    /// </summary>
    public virtual Task<ToolCallConfirmationDetails> GetConfirmationDetailsAsync(CancellationToken cancellationToken)
    {
        var name = GetType().Name;
        if (name.EndsWith("Invocation", StringComparison.Ordinal))
        {
            name = name[..^"Invocation".Length];
        }

        ToolCallConfirmationDetails details = new ToolInfoConfirmationDetails
        {
            Title = $"Confirm {name}",
            Prompt = GetDescription(),
            // No-op: persistence is handled by the scheduler via PermissionManager rules.
            OnConfirm = static (_, _) => Task.CompletedTask,
        };
        return Task.FromResult(details);
    }

    public abstract Task<ToolResult> ExecuteAsync(CancellationToken cancellationToken, Action<ToolResultDisplay>? updateOutput = null);
}
