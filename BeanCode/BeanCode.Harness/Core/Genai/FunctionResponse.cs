using System.Text.Json.Nodes;

namespace BeanCode.Harness.Core.Genai;

public sealed record FunctionResponse
{
    public string? Id { get; init; }

    public string? Name { get; init; }

    public JsonObject? Response { get; init; }

    public IReadOnlyList<Part>? Parts { get; init; }
}
