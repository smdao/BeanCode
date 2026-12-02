using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// Turns what a tool returned into the <c>functionResponse</c> part the model receives
/// (<c>convertToFunctionResponse</c> / <c>convertToFunctionErrorResponse</c>, <c>core/coreToolScheduler.ts:991-1183</c>).
/// </summary>
public static class ToolResponse
{
    /// <summary>The <c>output</c> written when a tool returned no text (<c>TOOL_SUCCEEDED_OUTPUT</c>, <c>generateContentResponseUtilities.ts:36</c>).</summary>
    public const string ToolSucceededOutput = "Tool execution succeeded.";

    /// <summary>
    /// <c>{ functionResponse: { id, name, response: { output }, parts? } }</c>. A string, a text part or a one-element list with a
    /// text part gives that text; a list gives its texts joined by <c>\n</c> (no text: <see cref="ToolSucceededOutput"/>) with inline
    /// data carried in the nested <c>parts</c> of the response; a lone <c>functionResponse</c> part passes through unchanged; any
    /// other part kind yields <see cref="ToolSucceededOutput"/>.
    /// </summary>
    public static IReadOnlyList<Part> ConvertToFunctionResponse(string toolName, string callId, PartListUnion llmContent)
    {
        // TODO(port): S-80 producer provenance/recovery metadata (rawOutputSize, truncatedByProducer, recoveryText) attached to the response parts — skipped because output-size accounting is not in Phase 1
        // TODO(port): S-20 fileData parts and the MCP `response.content` array of a passed-through functionResponse — skipped because media and MCP results are not in Phase 1
        if (llmContent.IsString)
        {
            return [CreateFunctionResponsePart(callId, toolName, llmContent.Text!)];
        }

        var parts = llmContent.ToParts();
        if (parts.Count != 1)
        {
            // Extract text and media from all parts so that EVERYTHING is inside the FunctionResponse; other part kinds
            // (functionCall, ...) do not belong inside a tool result and are dropped.
            var texts = new List<string>();
            var media = new List<Part>();
            foreach (var part in parts)
            {
                if (part.Text is not null)
                {
                    texts.Add(part.Text);
                }
                else if (part.InlineData is not null)
                {
                    media.Add(new Part { InlineData = part.InlineData, PartMetadata = part.PartMetadata });
                }
            }

            var output = texts.Count > 0 ? string.Join('\n', texts) : ToolSucceededOutput;
            return [CreateFunctionResponsePart(callId, toolName, output, media)];
        }

        var single = parts[0];
        if (single.FunctionResponse is not null)
        {
            // Already a functionResponse: pass it through as it is.
            return [single];
        }

        if (single.InlineData is not null)
        {
            return [CreateFunctionResponsePart(callId, toolName, string.Empty, [new Part { InlineData = single.InlineData, PartMetadata = single.PartMetadata }])];
        }

        if (single.Text is not null)
        {
            return [CreateFunctionResponsePart(callId, toolName, single.Text)];
        }

        return [CreateFunctionResponsePart(callId, toolName, ToolSucceededOutput)];
    }

    /// <summary>
    /// The error variant: the same response with <c>output</c> replaced by <c>error</c> — an existing non-blank <c>error</c> wins,
    /// then a non-blank <c>output</c> that is not the success placeholder, then <paramref name="fallbackError"/> — keeping the
    /// other response fields and the media parts.
    /// </summary>
    public static IReadOnlyList<Part> ConvertToFunctionErrorResponse(string toolName, string callId, PartListUnion llmContent, string fallbackError)
    {
        var converted = ConvertToFunctionResponse(toolName, callId, llmContent);
        var result = new List<Part>(converted.Count);
        foreach (var part in converted)
        {
            if (part.FunctionResponse is not { } functionResponse)
            {
                result.Add(part);
                continue;
            }

            var response = functionResponse.Response is { } existing ? (JsonObject)existing.DeepClone() : [];
            var existingError = response["error"] is JsonValue e && e.TryGetValue<string>(out var errorText) ? errorText : null;
            var output = response["output"] is JsonValue o && o.TryGetValue<string>(out var outputText) ? outputText : null;
            var error = !string.IsNullOrWhiteSpace(existingError)
                ? existingError
                : !string.IsNullOrWhiteSpace(output) && output != ToolSucceededOutput ? output : fallbackError;

            response.Remove("output");
            response["error"] = error;
            result.Add(part with { FunctionResponse = functionResponse with { Response = response } });
        }

        return result;
    }

    private static Part CreateFunctionResponsePart(string callId, string toolName, string output, IReadOnlyList<Part>? mediaParts = null) => new()
    {
        FunctionResponse = new FunctionResponse
        {
            Id = callId,
            Name = toolName,
            Response = new JsonObject { ["output"] = output },
            Parts = mediaParts is { Count: > 0 } ? mediaParts : null,
        },
    };
}
