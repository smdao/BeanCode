using System.Text.Json.Nodes;

namespace BeanCode.Harness.Providers.OpenAI;

// DTOs of the OpenAI chat-completions wire (response and stream chunks), read tolerantly from JSON. Providers differ in
// what they send (numbers as strings, nulls, extra fields, `reasoning` vs `reasoning_content`), so nothing here throws on
// an unexpected shape: a field of the wrong type reads as absent, exactly as the upstream converter's `typeof` checks do.

/// <summary><c>usage</c> of a completion or a chunk. Counts are read as numbers when they are numbers, else absent.</summary>
public sealed record CompletionUsage(
    double? PromptTokens,
    double? CompletionTokens,
    double? TotalTokens,
    double? CachedTokensInDetails,
    double? CachedTokensTopLevel,
    double? ReasoningTokens)
{
    public static CompletionUsage? From(JsonNode? node)
    {
        if (node is not JsonObject usage)
        {
            return null;
        }

        var promptDetails = usage["prompt_tokens_details"] as JsonObject;
        var completionDetails = usage["completion_tokens_details"] as JsonObject;
        return new CompletionUsage(
            WireJson.Number(usage["prompt_tokens"]),
            WireJson.Number(usage["completion_tokens"]),
            WireJson.Number(usage["total_tokens"]),
            WireJson.Number(promptDetails?["cached_tokens"]),
            WireJson.Number(usage["cached_tokens"]),
            WireJson.Number(completionDetails?["reasoning_tokens"]));
        // TODO(port): S-87 prompt_tokens_details.cache_write_tokens and the gen-ai usage provenance (setGenAiUsageProvenance) — skipped because telemetry is a non-goal
    }
}

/// <summary>One tool-call delta of a stream chunk (<c>choices[0].delta.tool_calls[]</c>).</summary>
/// <param name="Index">The provider index; <c>null</c> when absent (the converter then uses 0).</param>
/// <param name="Id">The call id.</param>
/// <param name="FunctionName">Present when the delta has a <c>function</c> object carrying a name.</param>
/// <param name="FunctionArguments">The argument fragment; <c>null</c> when absent.</param>
public sealed record DeltaToolCall(long? Index, string? Id, string? FunctionName, string? FunctionArguments);

public sealed record ChunkDelta(
    string? Content,
    string? ReasoningContent,
    string? Reasoning,
    IReadOnlyList<DeltaToolCall>? ToolCalls);

public sealed record ChunkChoice(int Index, ChunkDelta? Delta, string? FinishReason);

/// <summary>A streamed <c>chat.completion.chunk</c>.</summary>
public sealed record ChatCompletionChunk(
    string? Id,
    long? Created,
    string? Model,
    IReadOnlyList<ChunkChoice> Choices,
    CompletionUsage? Usage)
{
    public static ChatCompletionChunk FromJson(JsonObject chunk)
    {
        var choices = new List<ChunkChoice>();
        if (chunk["choices"] is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not JsonObject choice)
                {
                    continue;
                }

                ChunkDelta? delta = null;
                if (choice["delta"] is JsonObject d)
                {
                    List<DeltaToolCall>? toolCalls = null;
                    if (d["tool_calls"] is JsonArray calls)
                    {
                        toolCalls = [];
                        foreach (var call in calls)
                        {
                            if (call is JsonObject c)
                            {
                                var function = c["function"] as JsonObject;
                                toolCalls.Add(new DeltaToolCall(
                                    WireJson.ProviderIndex(c["index"]),
                                    WireJson.Text(c["id"]),
                                    WireJson.Text(function?["name"]),
                                    WireJson.Text(function?["arguments"])));
                            }
                        }
                    }

                    delta = new ChunkDelta(
                        WireJson.Text(d["content"]),
                        WireJson.Text(d["reasoning_content"]),
                        WireJson.Text(d["reasoning"]),
                        toolCalls);
                }

                choices.Add(new ChunkChoice((int)(WireJson.Integer(choice["index"]) ?? 0), delta, WireJson.FinishReason(choice["finish_reason"])));
            }
        }

        return new ChatCompletionChunk(
            WireJson.Text(chunk["id"]),
            WireJson.Integer(chunk["created"]),
            WireJson.Text(chunk["model"]),
            choices,
            CompletionUsage.From(chunk["usage"]));
    }

    /// <summary>Parses chunk JSON text (last duplicate key wins); <c>null</c> when it is not a JSON object.</summary>
    public static ChatCompletionChunk? Parse(string json) =>
        SafeJson.TryParse(json, out var node) && node is JsonObject obj ? FromJson(obj) : null;
}

/// <summary>A tool call of a non-streamed message.</summary>
/// <param name="Id">The call id.</param>
/// <param name="HasFunction">False when the entry has no <c>function</c> object (it is skipped).</param>
public sealed record MessageToolCall(string? Id, bool HasFunction, string? FunctionName, string? FunctionArguments);

public sealed record CompletionMessage(
    string? Content,
    string? ReasoningContent,
    string? Reasoning,
    IReadOnlyList<MessageToolCall>? ToolCalls);

public sealed record CompletionChoice(CompletionMessage? Message, string? FinishReason);

/// <summary>A non-streamed <c>chat.completion</c>.</summary>
public sealed record ChatCompletion(
    string? Id,
    long? Created,
    string? Model,
    IReadOnlyList<CompletionChoice> Choices,
    CompletionUsage? Usage)
{
    public static ChatCompletion FromJson(JsonObject completion)
    {
        var choices = new List<CompletionChoice>();
        if (completion["choices"] is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not JsonObject choice)
                {
                    continue;
                }

                CompletionMessage? message = null;
                if (choice["message"] is JsonObject m)
                {
                    List<MessageToolCall>? toolCalls = null;
                    if (m["tool_calls"] is JsonArray calls)
                    {
                        toolCalls = [];
                        foreach (var call in calls)
                        {
                            if (call is JsonObject c)
                            {
                                var function = c["function"] as JsonObject;
                                toolCalls.Add(new MessageToolCall(
                                    WireJson.Text(c["id"]),
                                    function is not null,
                                    WireJson.Text(function?["name"]),
                                    WireJson.Text(function?["arguments"])));
                            }
                        }
                    }

                    message = new CompletionMessage(
                        WireJson.Text(m["content"]),
                        WireJson.Text(m["reasoning_content"]),
                        WireJson.Text(m["reasoning"]),
                        toolCalls);
                }

                choices.Add(new CompletionChoice(message, WireJson.FinishReason(choice["finish_reason"])));
            }
        }

        return new ChatCompletion(
            WireJson.Text(completion["id"]),
            WireJson.Integer(completion["created"]),
            WireJson.Text(completion["model"]),
            choices,
            CompletionUsage.From(completion["usage"]));
    }

    public static ChatCompletion? Parse(string json) =>
        SafeJson.TryParse(json, out var node) && node is JsonObject obj ? FromJson(obj) : null;
}

internal static class WireJson
{
    /// <summary>A JSON string, else <c>null</c> (JS <c>typeof x === 'string'</c>).</summary>
    public static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A JSON number, else <c>null</c> (JS <c>typeof x === 'number'</c>).</summary>
    public static double? Number(JsonNode? node)
    {
        // CLR-backed numbers (built in code) and element-backed ones (parsed) do not convert alike through
        // TryGetValue<T>; the JSON text reads both. A string, boolean or null is not a number.
        if (node is not JsonValue value || value.TryGetValue<string>(out _))
        {
            return null;
        }

        return double.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number)
            ? number
            : null;
    }

    /// <summary>
    /// A tool-call <c>index</c>: <c>null</c> when absent, the integer when it is one, and -1 (rejected by the parser as an
    /// invalid index) for anything else — upstream rejects a non-integer index via <c>Number.isSafeInteger</c>.
    /// </summary>
    public static long? ProviderIndex(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        var number = Number(node);
        return number is { } n && n == Math.Floor(n) && Math.Abs(n) <= 9007199254740991d ? (long)n : -1;
    }

    public static long? Integer(JsonNode? node) => Number(node) is { } number ? (long)Math.Truncate(number) : null;

    /// <summary>
    /// <c>finish_reason</c>: a string, <c>null</c> when absent or JSON null, and for any other scalar (a malformed
    /// gateway sending <c>42</c>) its JSON text — truthy like in JS, and unmapped, so it reads as an unspecified reason.
    /// </summary>
    public static string? FinishReason(JsonNode? node) => node switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonValue value => value.ToJsonString(),
        _ => node.ToJsonString(),
    };
}
