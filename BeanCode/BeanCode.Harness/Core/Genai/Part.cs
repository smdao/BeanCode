using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Genai;

/// <summary>
/// A bag of optional fields like <c>Part</c> of <c>@google/genai</c> (plan A-18), not a union, so JSON
/// round-trips match the wire shape.
/// </summary>
public sealed record Part
{
    /// <summary>Key in <see cref="PartMetadata"/> that keeps the raw provider id of a renamed call.</summary>
    public const string ProviderToolCallIdMetadata = "providerToolCallId";

    /// <summary>Key in <see cref="PartMetadata"/> that marks a response synthesised for a skipped loop call.</summary>
    public const string ToolLoopSkippedMetadata = "toolLoopSkipped";

    /// <summary>Key in <see cref="PartMetadata"/> of an inline picture that a tool returned (not one the user attached): its value is what the picture shows.</summary>
    public const string ToolImageMetadata = "toolImage";

    /// <summary>Key in <see cref="PartMetadata"/> of a tool picture: how many tokens it costs the model, when its tool said.</summary>
    public const string ToolImageTokensMetadata = "toolImageTokens";

    public string? Text { get; init; }

    public bool? Thought { get; init; }

    public string? ThoughtSignature { get; init; }

    public FunctionCall? FunctionCall { get; init; }

    public FunctionResponse? FunctionResponse { get; init; }

    public InlineData? InlineData { get; init; }

    public JsonObject? PartMetadata { get; init; }

    // TODO(port): S-20 Part.fileData/videoMetadata/executableCode/codeExecutionResult — skipped because media and Gemini code-execution parts are out of scope (text-only Phase 1)

    /// <summary>
    /// Upstream non-enumerable <c>OPENAI_REASONING_THOUGHT_MARKER</c> (<c>utils/thoughtUtils.ts:14-26</c>):
    /// decides the <c>ThoughtSummary</c> shape. Not serialised.
    /// </summary>
    [JsonIgnore]
    public bool IsOpenAiReasoningThought { get; init; }

    public static Part FromText(string text) => new() { Text = text };
}
