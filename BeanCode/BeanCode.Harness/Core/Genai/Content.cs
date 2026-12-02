namespace BeanCode.Harness.Core.Genai;

/// <summary>One conversation turn (<c>role</c> is <c>user</c> or <c>model</c>).</summary>
public sealed record Content
{
    public string? Role { get; init; }

    public IReadOnlyList<Part>? Parts { get; init; }

    public static Content User(params Part[] parts) => new() { Role = "user", Parts = parts };

    public static Content Model(params Part[] parts) => new() { Role = "model", Parts = parts };
}
