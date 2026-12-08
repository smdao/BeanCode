using System.Text.Json.Nodes;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>Why a tool-call argument buffer is not a JSON object (<c>core/tool-call-arguments.ts</c>).</summary>
public enum ToolCallArgumentsFailure
{
    None,
    MalformedJson,
    NonObject,
}

/// <summary>Result of <see cref="ToolCallArguments.Parse"/>.</summary>
public readonly record struct ToolCallArgumentsParseResult(bool Ok, JsonObject? Value, ToolCallArgumentsFailure Reason);

public static class ToolCallArguments
{
    /// <summary>Strictly parses a completed tool-call argument buffer as a JSON object (<c>parseToolCallArguments</c>).</summary>
    public static ToolCallArgumentsParseResult Parse(string json)
    {
        if (!SafeJson.TryParse(json, out var value))
        {
            return new ToolCallArgumentsParseResult(false, null, ToolCallArgumentsFailure.MalformedJson);
        }

        return value is JsonObject obj
            ? new ToolCallArgumentsParseResult(true, obj, ToolCallArgumentsFailure.None)
            : new ToolCallArgumentsParseResult(false, null, ToolCallArgumentsFailure.NonObject);
    }
}
