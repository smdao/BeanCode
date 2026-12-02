namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// Thrown by <c>GetConfirmationDetailsAsync</c> when it needs to surface a structured
/// <see cref="ToolErrorType"/> to the scheduler instead of a generic unhandled exception
/// (<c>tools/tool-error.ts</c>).
/// </summary>
public sealed class StructuredToolError(string message, ToolErrorType errorType) : Exception(message)
{
    public ToolErrorType ErrorType { get; } = errorType;
}

/// <summary>
/// The parameters of a tool call failed validation (<see cref="BaseDeclarativeTool.Build"/>). Derives from
/// <see cref="InvalidOperationException"/> (upstream throws a plain <c>Error</c>); the message is what the model sees.
/// </summary>
public sealed class ToolValidationException(string message) : InvalidOperationException(message);
