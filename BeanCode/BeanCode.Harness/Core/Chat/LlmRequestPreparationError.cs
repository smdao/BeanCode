namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// A request could not be prepared durably (<c>LlmRequestPreparationError</c>, <c>core/llm-chat.ts:685-689</c>).
/// <see cref="Turn"/> rethrows it instead of turning it into an <c>Error</c> event.
/// </summary>
public sealed class LlmRequestPreparationError(Exception? cause)
    : Exception("Model request durability preparation failed.", cause);
