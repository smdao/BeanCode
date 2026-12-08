namespace BeanCode.Harness.Core.Agent;

/// <summary>A tool was called with an argument it cannot use; the message goes back to the model.</summary>
internal sealed class ToolArgumentException(string message) : Exception(message);
