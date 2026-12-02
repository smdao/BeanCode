namespace BeanCode.Harness.Core.Genai;

public sealed record InlineData
{
    public required string MimeType { get; init; }

    public required string Data { get; init; }

    public string? DisplayName { get; init; }
}
