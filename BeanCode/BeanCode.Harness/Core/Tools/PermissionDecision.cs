using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// The result of a permission evaluation for a tool or command (<c>permissions/types.ts:12</c>).
/// <c>Default</c> means no explicit rule matched and the approval mode decides.
/// </summary>
public enum PermissionDecision
{
    [JsonStringEnumMemberName("allow")] Allow,
    [JsonStringEnumMemberName("ask")] Ask,
    [JsonStringEnumMemberName("deny")] Deny,
    [JsonStringEnumMemberName("default")] Default,
}
