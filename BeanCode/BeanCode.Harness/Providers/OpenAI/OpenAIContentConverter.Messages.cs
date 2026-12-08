using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Providers.OpenAI;

// History cleanup passes of converter.ts: cleanOrphanedToolCalls (2361-2516) and normalizeAssistantMessages (2522-2593).
public static partial class OpenAIContentConverter
{
    /// <summary>
    /// Cleans orphaned tool calls from the message history to prevent OpenAI API errors: a tool call survives only when
    /// its tool response is in the contiguous tool-response block right after its assistant message (duplicate ids and
    /// ids that already survived earlier are dropped), and a tool response survives only with its call. Assumes each
    /// consecutive assistant run carries its tool batch on the last message.
    /// </summary>
    internal static List<OpenAiMessage> CleanOrphanedToolCalls(List<OpenAiMessage> messages)
    {
        // TODO(port): S-20 split tool media messages (isSplitToolMediaMessage) in the adjacency scan and in the cleanup — skipped because media parts are not ported
        var cleaned = new List<OpenAiMessage>();
        var validToolCallsByAssistant = new Dictionary<int, List<OpenAiToolCall>>();
        var validToolResponseIndexesByAssistant = new Dictionary<int, List<int>>();
        var emittedWithAssistant = new HashSet<int>();
        var survivingToolCallIds = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (!message.HasToolCalls)
            {
                continue;
            }

            var candidateToolCalls = new List<OpenAiToolCall>();
            var candidateToolCallIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var toolCall in message.ToolCalls!)
            {
                var id = toolCall.Id;
                if (string.IsNullOrEmpty(id) || survivingToolCallIds.Contains(id))
                {
                    continue;
                }

                if (!candidateToolCallIds.Add(id))
                {
                    continue;
                }

                candidateToolCalls.Add(toolCall);
            }

            var adjacentToolResponseIds = new HashSet<string>(StringComparer.Ordinal);
            var toolResponseIndexes = new List<int>();

            for (var nextIndex = index + 1; nextIndex < messages.Count; nextIndex++)
            {
                var nextMessage = messages[nextIndex];
                if (nextMessage.Role != "tool")
                {
                    break;
                }

                if (string.IsNullOrEmpty(nextMessage.ToolCallId))
                {
                    continue;
                }

                if (candidateToolCallIds.Contains(nextMessage.ToolCallId) && adjacentToolResponseIds.Add(nextMessage.ToolCallId))
                {
                    toolResponseIndexes.Add(nextIndex);
                }

                // Other tool responses in this block may belong to another assistant.
            }

            var validToolCalls = candidateToolCalls.Where(call => adjacentToolResponseIds.Contains(call.Id)).ToList();
            foreach (var toolCall in validToolCalls)
            {
                survivingToolCallIds.Add(toolCall.Id);
            }

            validToolCallsByAssistant[index] = validToolCalls;
            validToolResponseIndexesByAssistant[index] = toolResponseIndexes;
        }

        for (var index = 0; index < messages.Count; index++)
        {
            if (emittedWithAssistant.Contains(index))
            {
                continue;
            }

            var message = messages[index];
            if (message.HasToolCalls)
            {
                var reasoningContent = message.ReasoningContent;
                var validToolCalls = validToolCallsByAssistant.GetValueOrDefault(index) ?? [];

                if (validToolCalls.Count > 0)
                {
                    var cleanedMessage = message.Clone();
                    cleanedMessage.ToolCalls = validToolCalls;
                    cleaned.Add(cleanedMessage);

                    foreach (var toolResponseIndex in validToolResponseIndexesByAssistant.GetValueOrDefault(index) ?? [])
                    {
                        cleaned.Add(messages[toolResponseIndex]);
                        emittedWithAssistant.Add(toolResponseIndex);
                    }
                }
                else if ((message.Text is { } text && JsCompat.Trim(text).Length > 0) || !string.IsNullOrEmpty(reasoningContent))
                {
                    // Keep text/reasoning content, but remove orphaned tool calls.
                    var cleanedMessage = message.Clone();
                    cleanedMessage.ToolCalls = null;
                    cleaned.Add(cleanedMessage);
                }
                else
                {
                    Logger.Debug(
                        $"cleanOrphanedToolCalls: dropping assistant with {message.ToolCalls!.Count} orphaned tool call(s) and no text/reasoning content");
                }
            }
            else if (message.Role == "tool")
            {
                Logger.Debug(
                    $"cleanOrphanedToolCalls: dropping orphaned tool response {(string.IsNullOrEmpty(message.ToolCallId) ? "<empty>" : message.ToolCallId)}");
            }
            else
            {
                cleaned.Add(message);
            }
        }

        return cleaned;
    }

    /// <summary>
    /// Preserves reasoning/text segments while keeping each tool batch adjacent to its results: consecutive assistant
    /// messages are merged (a message that starts new reasoning stays separate), and the tool calls of a run move onto its
    /// last assistant message. Chat cannot interleave assistant segments with unreturned calls.
    /// </summary>
    internal static List<OpenAiMessage> NormalizeAssistantMessages(List<OpenAiMessage> messages)
    {
        var normalized = new List<OpenAiMessage>();
        var toolCalls = new List<OpenAiToolCall>();

        void FlushToolCalls()
        {
            if (toolCalls.Count == 0)
            {
                return;
            }

            var last = normalized.Count > 0 ? normalized[^1] : null;
            if (last is { Role: "assistant" })
            {
                last.ToolCalls = toolCalls;
            }
            else
            {
                normalized.Add(new OpenAiMessage { Role = "assistant", Text = null, ToolCalls = toolCalls });
            }

            toolCalls = [];
        }

        foreach (var message in messages)
        {
            if (message.Role != "assistant")
            {
                FlushToolCalls();
                normalized.Add(message);
                continue;
            }

            // const { tool_calls: calls = [], ...next } = message;
            var calls = message.ToolCalls ?? [];
            var next = message.Clone();
            next.ToolCalls = null;

            var last = normalized.Count > 0 ? normalized[^1] : null;
            var lastAssistant = last is { Role: "assistant" } ? last : null;
            var startsNewReasoning = !string.IsNullOrEmpty(next.ReasoningContent);
            toolCalls.AddRange(calls);

            // JS falsy content: null or ''; an array (even empty) is truthy.
            var nextHasContent = next.TextParts is not null || !string.IsNullOrEmpty(next.Text);
            if (!nextHasContent && string.IsNullOrEmpty(next.ReasoningContent) && calls.Count > 0)
            {
                continue;
            }

            if (lastAssistant is null || startsNewReasoning)
            {
                normalized.Add(next);
                continue;
            }

            var reasoning = (lastAssistant.ReasoningContent ?? string.Empty) + (next.ReasoningContent ?? string.Empty);
            if (reasoning.Length > 0)
            {
                lastAssistant.ReasoningContent = reasoning;
            }

            if (lastAssistant.TextParts is not null || next.TextParts is not null)
            {
                lastAssistant.TextParts = [.. AsParts(lastAssistant), .. AsParts(next)];
                lastAssistant.Text = null;
            }
            else
            {
                var text = (lastAssistant.Text ?? string.Empty) + (next.Text ?? string.Empty);
                lastAssistant.Text = text.Length > 0 ? text : (reasoning.Length > 0 ? string.Empty : null);
            }
        }

        FlushToolCalls();
        return normalized;
    }

    private static IEnumerable<string> AsParts(OpenAiMessage message)
    {
        if (message.TextParts is { } parts)
        {
            return parts;
        }

        return string.IsNullOrEmpty(message.Text) ? [] : [message.Text];
    }
}
