using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Permissions;

/// <summary>Approval modes (<c>config/approval-mode.ts:7-13</c>); wire names verbatim.</summary>
public enum ApprovalMode
{
    [JsonStringEnumMemberName("plan")] Plan,
    [JsonStringEnumMemberName("default")] Default,
    [JsonStringEnumMemberName("auto-edit")] AutoEdit,
    /// <summary>Exists on the wire, but without the classifier it behaves exactly like <see cref="Default"/> (plan A-09).</summary>
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("yolo")] Yolo,
}

public static class ApprovalModes
{
    public static IReadOnlyList<ApprovalMode> All { get; } =
        [ApprovalMode.Plan, ApprovalMode.Default, ApprovalMode.AutoEdit, ApprovalMode.Auto, ApprovalMode.Yolo];

    /// <summary>The wire string of a mode (<c>plan</c>, <c>default</c>, <c>auto-edit</c>, <c>auto</c>, <c>yolo</c>).</summary>
    public static string ToWire(this ApprovalMode mode) => mode switch
    {
        ApprovalMode.Plan => "plan",
        ApprovalMode.Default => "default",
        ApprovalMode.AutoEdit => "auto-edit",
        ApprovalMode.Auto => "auto",
        ApprovalMode.Yolo => "yolo",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    public static bool TryParse(string? wire, out ApprovalMode mode)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.ToWire(), wire, StringComparison.Ordinal))
            {
                mode = candidate;
                return true;
            }
        }

        mode = ApprovalMode.Default;
        return false;
    }
}
