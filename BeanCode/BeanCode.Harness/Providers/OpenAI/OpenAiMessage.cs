using System.Text.Json.Nodes;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>A function tool call of an assistant message (<c>type</c> is always <c>function</c>).</summary>
public sealed record OpenAiToolCall(string Id, string Name, string Arguments);

/// <summary>How the content of a tool-result message is shaped on the wire (<c>toolResultContentFormat</c>).</summary>
public enum ToolResultContentFormat
{
    /// <summary>Text parts: <c>[{"type":"text","text":"..."}]</c> (the upstream default).</summary>
    Parts,

    /// <summary>One string, text parts joined with <c>\n</c> (plan A-15: the default of this port; LM Studio and old chat templates only read strings).</summary>
    String,
}

/// <summary>
/// One chat-completions request message, mutable like the JS objects the upstream cleanup passes rewrite. The content
/// is exactly one of: null (<see cref="Text"/> and <see cref="TextParts"/> both null), a string, or an array of text
/// parts. Media parts are skipped in this port (S-20), so an array only ever holds <c>{"type":"text"}</c> parts.
/// </summary>
public sealed class OpenAiMessage
{
    public required string Role { get; init; }

    /// <summary>String content.</summary>
    public string? Text { get; set; }

    /// <summary>Array content made of text parts.</summary>
    public List<string>? TextParts { get; set; }

    /// <summary>Assistant tool calls; <c>null</c> when the key is absent.</summary>
    public List<OpenAiToolCall>? ToolCalls { get; set; }

    public string? ReasoningContent { get; set; }

    /// <summary>The tool message's <c>tool_call_id</c>.</summary>
    public string? ToolCallId { get; set; }

    public bool HasToolCalls => Role == "assistant" && ToolCalls is { Count: > 0 };

    public OpenAiMessage Clone() => new()
    {
        Role = Role,
        Text = Text,
        TextParts = TextParts is null ? null : [.. TextParts],
        ToolCalls = ToolCalls is null ? null : [.. ToolCalls],
        ReasoningContent = ReasoningContent,
        ToolCallId = ToolCallId,
    };

    /// <summary>The wire form. <c>content</c> is always written (as <c>null</c> when empty), like the OpenAI SDK objects.</summary>
    public JsonObject ToJson()
    {
        var message = new JsonObject { ["role"] = Role };
        if (TextParts is not null)
        {
            var parts = new JsonArray();
            foreach (var text in TextParts)
            {
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
            }

            message["content"] = parts;
        }
        else
        {
            message["content"] = Text is null ? null : JsonValue.Create(Text);
        }

        if (ToolCalls is not null)
        {
            var calls = new JsonArray();
            foreach (var call in ToolCalls)
            {
                calls.Add(new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.Arguments },
                });
            }

            message["tool_calls"] = calls;
        }

        if (ReasoningContent is not null)
        {
            message["reasoning_content"] = ReasoningContent;
        }

        if (ToolCallId is not null)
        {
            message["tool_call_id"] = ToolCallId;
        }

        return message;
    }

    public static JsonArray ToJsonArray(IEnumerable<OpenAiMessage> messages)
    {
        var array = new JsonArray();
        foreach (var message in messages)
        {
            array.Add(message.ToJson());
        }

        return array;
    }
}
