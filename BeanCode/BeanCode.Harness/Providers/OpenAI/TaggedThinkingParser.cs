using System.Text;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// Splits streamed text carrying <c>&lt;think&gt;</c> / <c>&lt;thinking&gt;</c> tags into thought and visible text parts
/// (<c>core/openaiContentGenerator/taggedThinkingParser.ts</c>). The parser uses a binary mode toggle rather than a tag
/// stack, so <c>&lt;think&gt;content&lt;/thinking&gt;</c> is valid and cross-matching is intentional. One instance per
/// stream (trap T-17).
/// </summary>
public sealed class TaggedThinkingParser
{
    private static readonly DebugLogger Logger = DebugLogger.Create("TAGGED_THINKING_PARSER");

    private static readonly string[] OpenTags = ["<think>", "<thinking>"];

    private static readonly string[] CloseTags = ["</think>", "</thinking>"];

    /// <summary>Longest tag length across all open/close variants (<c>&lt;/thinking&gt;</c> = 11).</summary>
    private static readonly int MaxTagLength = Math.Max(OpenTags.Max(t => t.Length), CloseTags.Max(t => t.Length));

    private bool _inThought;

    private string _buffer = string.Empty;

    public bool HasUnclosedThought() => _inThought;

    /// <summary>
    /// Parses a chunk. A trailing fragment that could be the start of a tag is buffered until the next call, unless
    /// <paramref name="final"/> is set, which flushes everything (an unclosed thought is flushed as a thought).
    /// </summary>
    public IReadOnlyList<Part> Parse(string chunk, bool final = false)
    {
        _buffer += chunk;

        // One lowercase copy per call (invariant lowercasing keeps every index aligned with the buffer; tags are ASCII).
        var lower = _buffer.ToLowerInvariant();

        var parts = new List<Part>();
        var segment = new StringBuilder();
        var index = 0;

        while (index < _buffer.Length)
        {
            var activeTags = _inThought ? CloseTags : OpenTags;
            var matchedTag = FindMatchingTag(lower, index, activeTags);

            if (matchedTag is not null)
            {
                Logger.Debug($"taggedThinking: detected tag \"{matchedTag}\" at offset {index}");
                AppendPart(parts, segment.ToString(), _inThought);
                segment.Clear();
                _inThought = !_inThought;
                index += matchedTag.Length;
                continue;
            }

            if (!final && IsPrefixOfAnyTag(lower, index, activeTags))
            {
                break;
            }

            segment.Append(_buffer[index]);
            index++;
        }

        if (index < _buffer.Length)
        {
            AppendPart(parts, segment.ToString(), _inThought);
            _buffer = _buffer[index..];
            Logger.Debug($"taggedThinking: emitted {parts.Count} part(s), buffered {_buffer.Length} char(s)");
            return parts;
        }

        _buffer = string.Empty;

        // Safety net: log when flushing an unclosed thought buffer to make this silent data-loss scenario observable.
        if (_inThought && segment.Length > 0)
        {
            Logger.Warn($"taggedThinking: flushing {segment.Length} chars of unclosed thought on stream end");
        }

        AppendPart(parts, segment.ToString(), _inThought);
        Logger.Debug($"taggedThinking: emitted {parts.Count} part(s), flush complete");
        return parts;
    }

    /// <summary>One-shot parse of a complete text (<c>parseTaggedThinkingText</c>).</summary>
    public static IReadOnlyList<Part> ParseText(string text) => new TaggedThinkingParser().Parse(text, final: true);

    private static void AppendPart(List<Part> parts, string text, bool thought)
    {
        if (text.Length == 0)
        {
            return;
        }

        parts.Add(thought ? new Part { Text = text, Thought = true } : new Part { Text = text });
    }

    /// <summary>Whether the suffix at <paramref name="offset"/> of the lowercased buffer is a proper prefix of any tag.</summary>
    private static bool IsPrefixOfAnyTag(string lower, int offset, string[] tags)
    {
        var remaining = lower.Length - offset;
        if (remaining <= 0)
        {
            return false;
        }

        // Longer than the longest tag: cannot be a prefix, bail without slicing.
        if (remaining > MaxTagLength)
        {
            return false;
        }

        foreach (var tag in tags)
        {
            if (string.CompareOrdinal(tag, 0, lower, offset, remaining) == 0 && tag.Length >= remaining)
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindMatchingTag(string lower, int offset, string[] tags)
    {
        foreach (var tag in tags)
        {
            if (offset + tag.Length <= lower.Length && string.CompareOrdinal(lower, offset, tag, 0, tag.Length) == 0)
            {
                return tag;
            }
        }

        return null;
    }
}
