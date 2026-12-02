using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Events;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// The exception a <see cref="Turn"/>'s <c>Error</c> event was built from, as the provider threw it, for a host
/// that reports it the way a direct <c>LlmChat</c> send does (<c>getStructuredErrorCause</c>). Held in a
/// side table keyed by identity so the event stays a plain value and the exception can be collected.
/// </summary>
public static class StructuredErrorCauses
{
    private static readonly ConditionalWeakTable<StructuredError, Exception> Causes = new();

    public static Exception? Get(StructuredError error) => Causes.TryGetValue(error, out var cause) ? cause : null;

    internal static void Set(StructuredError error, Exception cause) => Causes.AddOrUpdate(error, cause);
}
