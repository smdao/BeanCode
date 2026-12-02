namespace BeanCode.Harness.Core.Events;

/// <summary>
/// An error as the <c>Error</c> event carries it (<c>core/turn.ts:133-144</c>). <paramref name="RequestId"/> is
/// the provider request id, resolved while the original exception is still whole.
/// </summary>
public sealed record StructuredError(string Message, int? Status = null, string? RequestId = null);
// TODO(port): S-13 StructuredError.subscriptionQuota — skipped because subscription quota display is telemetry/account specific
