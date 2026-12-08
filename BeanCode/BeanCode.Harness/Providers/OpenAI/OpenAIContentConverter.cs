using System.Text;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Json;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// Converts between the Gemini-style <see cref="Content"/> model and OpenAI chat-completions messages
/// (<c>core/openaiContentGenerator/converter.ts</c>). This file is the request side; responses and chunks are in
/// <c>OpenAIContentConverter.Response.cs</c> and the history cleanup passes in <c>OpenAIContentConverter.Messages.cs</c>.
/// </summary>
public static partial class OpenAIContentConverter
{
    private static readonly DebugLogger Logger = DebugLogger.Create("CONVERTER");

    /// <summary>
    /// Converts the function declarations of <paramref name="tools"/> to the OpenAI <c>tools</c> array
    /// (<c>convertLlmToolsToOpenAI</c>). <c>parametersJsonSchema</c> is passed through unchanged (plan A-27): a copy, so
    /// the declaration is never mutated or re-parented.
    /// </summary>
    public static JsonArray ConvertLlmToolsToOpenAI(IReadOnlyList<Tool>? tools)
    {
        var openAiTools = new JsonArray();
        if (tools is null)
        {
            return openAiTools;
        }

        // TODO(port): S-22 convertSchema/relaxSchemaForFunctionCalling and the Gemini-format `parameters` conversion — skipped because built-in schemas are plain draft-07 (A-27)
        foreach (var tool in tools)
        {
            foreach (var function in tool.FunctionDeclarations ?? [])
            {
                if (string.IsNullOrEmpty(function.Name))
                {
                    continue;
                }

                var declaration = new JsonObject
                {
                    ["name"] = function.Name,
                    ["description"] = function.Description ?? string.Empty,
                };
                if (function.ParametersJsonSchema is { } schema)
                {
                    declaration["parameters"] = schema.DeepClone();
                }

                openAiTools.Add(new JsonObject { ["type"] = "function", ["function"] = declaration });
            }
        }

        return openAiTools;
    }

    /// <summary>
    /// Converts a Gemini-style request to OpenAI messages (<c>convertLlmRequestToOpenAI</c>): the system instruction, then
    /// every content, then the normalize → orphan cleanup → normalize passes (D-20).
    /// </summary>
    /// <param name="cleanOrphanToolCalls">When false the orphan cleanup pass is skipped.</param>
    public static List<OpenAiMessage> ConvertLlmRequestToOpenAI(
        GenerateContentParameters request,
        RequestContext requestContext,
        bool cleanOrphanToolCalls = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(requestContext);

        var messages = new List<OpenAiMessage>();

        // Handle system instruction from config
        AddSystemInstructionMessage(request, messages);

        // Handle contents
        foreach (var content in request.Contents)
        {
            ProcessContent(content, messages, requestContext);
        }

        messages = NormalizeAssistantMessages(messages);
        if (cleanOrphanToolCalls)
        {
            messages = CleanOrphanedToolCalls(messages);
            messages = NormalizeAssistantMessages(messages);
        }

        // TODO(port): S-20 evictOldestImagesBeyondCap — skipped because media parts are not ported (text-only Phase 1)
        return messages;
    }

    /// <summary>Extracts and adds the system instruction message from the request config.</summary>
    private static void AddSystemInstructionMessage(GenerateContentParameters request, List<OpenAiMessage> messages)
    {
        var systemText = request.Config?.SystemInstruction;
        if (!string.IsNullOrEmpty(systemText))
        {
            messages.Add(new OpenAiMessage { Role = "system", Text = systemText });
        }
    }

    /// <summary>Processes a single content item and converts it to OpenAI message(s).</summary>
    private static void ProcessContent(Content content, List<OpenAiMessage> messages, RequestContext requestContext)
    {
        // Upstream's isContentObject: a content needs both a role and a parts array.
        if (content.Role is null || content.Parts is null)
        {
            return;
        }

        var role = content.Role == "model" ? "assistant" : "user";

        var contentParts = new List<string>();
        var reasoningParts = new List<string>();
        var toolCalls = new List<OpenAiToolCall>();
        var toolCallIndex = 0;
        var emittedFunctionCallIds = new HashSet<string>(StringComparer.Ordinal);
        var emittedFunctionResponseIds = new HashSet<string>(StringComparer.Ordinal);

        // New history is normalized before reaching this converter. These local guards only keep already-corrupted or
        // programmatic duplicate parts from leaking duplicate ids into OpenAI payloads.
        // TODO(port): S-20 accumulatedSplitMedia (media in tool results moved to a follow-up user message) — skipped because media parts are not ported

        void FlushAssistantMessage()
        {
            if (contentParts.Count == 0 && toolCalls.Count == 0 && reasoningParts.Count == 0)
            {
                return;
            }

            var assistantTextContent = string.Concat(contentParts);
            var assistantMessage = new OpenAiMessage
            {
                Role = "assistant",

                // When there is reasoning content but no text, use "" instead of null. Some OpenAI-compatible providers
                // (e.g. Ollama) reject content: null when reasoning_content is present, returning HTTP 400. For
                // tool-call-only messages we keep null to stay spec-compliant.
                Text = assistantTextContent.Length > 0 ? assistantTextContent : (reasoningParts.Count > 0 ? string.Empty : null),
            };

            if (toolCalls.Count > 0)
            {
                assistantMessage.ToolCalls = [.. toolCalls];
            }

            var reasoningContent = string.Concat(reasoningParts);
            if (reasoningContent.Length > 0)
            {
                assistantMessage.ReasoningContent = reasoningContent;
            }

            messages.Add(assistantMessage);
            contentParts.Clear();
            reasoningParts.Clear();
            toolCalls.Clear();
        }

        foreach (var part in content.Parts)
        {
            if (part.Thought == true)
            {
                if (role == "assistant" && !string.IsNullOrEmpty(part.Text))
                {
                    if (contentParts.Count > 0 || toolCalls.Count > 0)
                    {
                        FlushAssistantMessage();
                    }

                    reasoningParts.Add(part.Text);
                }
            }

            if (!string.IsNullOrEmpty(part.Text) && part.Thought != true)
            {
                contentParts.Add(part.Text);
            }

            // TODO(port): S-20 createMediaContentPart (inlineData/fileData → image_url/input_audio/video_url/file) — skipped because media parts are not ported (text-only Phase 1)
            if (part.FunctionCall is { } functionCall && role == "assistant")
            {
                var callId = functionCall.Id;
                if (!string.IsNullOrEmpty(callId))
                {
                    if (!emittedFunctionCallIds.Add(callId))
                    {
                        Logger.Debug($"Dropping duplicate functionCall id={callId} while converting content");
                        continue;
                    }
                }

                // TODO(port): S-61 normalizeMcpToolName (legacy dotted MCP names) — skipped because MCP tools are Phase 2
                // TODO(port): S-26 thoughtSignature / extra_content.google.thought_signature on tool calls — skipped because they are Gemini-specific
                toolCalls.Add(new OpenAiToolCall(
                    string.IsNullOrEmpty(callId) ? $"call_{toolCallIndex}" : callId,
                    functionCall.Name ?? string.Empty,
                    (functionCall.Args ?? []).ToJsonString(HarnessJson.Options)));
                toolCallIndex++;
            }

            if (part.FunctionResponse is { } functionResponse && role == "user")
            {
                var responseId = functionResponse.Id;
                if (!string.IsNullOrEmpty(responseId))
                {
                    if (!emittedFunctionResponseIds.Add(responseId))
                    {
                        continue;
                    }
                }

                // Create tool message for the function response
                var toolMessage = CreateToolMessage(functionResponse);
                if (requestContext.ToolResultContentFormat == ToolResultContentFormat.String && toolMessage.TextParts is { } textParts)
                {
                    toolMessage.Text = string.Join("\n", textParts);
                    toolMessage.TextParts = null;
                }

                messages.Add(toolMessage);
            }
        }

        if (role == "assistant")
        {
            FlushAssistantMessage();
            return;
        }

        if (contentParts.Count > 0)
        {
            messages.Add(new OpenAiMessage { Role = "user", TextParts = [.. contentParts] });
        }
    }

    /// <summary>
    /// The text of a function response (<c>extractFunctionResponseContent</c>): <c>output</c> when it is a string, else
    /// <c>error</c> when it is a string, else the JSON of the whole response.
    /// </summary>
    private static string ExtractFunctionResponseContent(JsonObject? response)
    {
        if (response is null)
        {
            return string.Empty;
        }

        if (response["output"] is JsonValue output && output.TryGetValue<string>(out var outputText))
        {
            return outputText;
        }

        if (response["error"] is JsonValue error && error.TryGetValue<string>(out var errorText))
        {
            return errorText;
        }

        return response.ToJsonString(HarnessJson.Options);
    }

    /// <summary>
    /// Creates a tool message from a function response (<c>createToolMessage</c>). A message is always returned, even
    /// when the content is empty: OpenAI requires every tool call to have a tool response, and empty results are valid
    /// (reading an empty file, an operation with no output).
    /// </summary>
    private static OpenAiMessage CreateToolMessage(FunctionResponse response)
    {
        var textContent = ExtractFunctionResponseContent(response.Response);
        var contentParts = new List<string>();

        // Add text content first if present
        if (textContent.Length > 0)
        {
            contentParts.Add(textContent);
        }

        // Nested parts: text placeholders (for example from the compaction slimmer) are passed through as text.
        // TODO(port): S-20 media in functionResponse.parts (image/audio/video/file) — skipped because media parts are not ported
        foreach (var part in response.Parts ?? [])
        {
            if (part.Text is { Length: > 0 } text)
            {
                contentParts.Add(text);
            }
        }

        if (contentParts.Count == 0)
        {
            // Empty tool results are valid: an empty string content.
            return new OpenAiMessage { Role = "tool", ToolCallId = response.Id ?? string.Empty, Text = string.Empty };
        }

        return new OpenAiMessage { Role = "tool", ToolCallId = response.Id ?? string.Empty, TextParts = contentParts };
    }
}
