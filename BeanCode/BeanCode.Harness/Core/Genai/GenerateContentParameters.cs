using System.Text.Json.Nodes;

namespace BeanCode.Harness.Core.Genai;

public sealed record FunctionDeclaration
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public JsonObject? ParametersJsonSchema { get; init; }
}

public sealed record Tool
{
    public IReadOnlyList<FunctionDeclaration>? FunctionDeclarations { get; init; }
}

public sealed record GenerateContentConfig
{
    public string? SystemInstruction { get; init; }

    public IReadOnlyList<Tool>? Tools { get; init; }

    public int? MaxOutputTokens { get; init; }

    public double? Temperature { get; init; }

    public double? TopP { get; init; }
}

public sealed record GenerateContentParameters
{
    public required string Model { get; init; }

    public required IReadOnlyList<Content> Contents { get; init; }

    public GenerateContentConfig? Config { get; init; }
}
