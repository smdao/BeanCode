using System.Text;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Part-level helpers of <c>llm-chat.ts</c>: validity predicates, consolidation of a streamed response into history
/// parts, and the merge of delivered text with a continuation. Parts are immutable records, so every helper returns new
/// parts instead of editing in place (trap T-12).
/// </summary>
public static class ModelResponseParts
{
    /// <summary><c>GEMINI_EMPTY_CONTENT_PLACEHOLDER</c>: filler some models emit after tool results; filtering and validation stay in sync on it.</summary>
    public const string EmptyContentPlaceholder = "(empty content)";

    /// <summary>
    /// Finish reasons that positively mean the answer is closed (<c>CLOSED_FINISH_REASONS</c>): a completed or definitively
    /// blocked response leaves nothing a continuation could resume. Deliberately a deny-list: values that carry no
    /// completeness information must fail open to continuable.
    /// </summary>
    public static IReadOnlySet<string> ClosedFinishReasons { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        FinishReason.STOP,
        FinishReason.SAFETY,
        FinishReason.RECITATION,
        FinishReason.BLOCKLIST,
        FinishReason.PROHIBITED_CONTENT,
        FinishReason.SPII,
    };

    /// <summary><c>isValidNonThoughtTextPart</c>.</summary>
    public static bool IsValidNonThoughtTextPart(Part part) =>
        part.Text is not null
        && part.Thought != true
        && string.IsNullOrEmpty(part.ThoughtSignature)
        && part.FunctionCall is null
        && part.FunctionResponse is null
        && part.InlineData is null;

    /// <summary><c>isPlainTextPart</c>.</summary>
    public static bool IsPlainTextPart(Part? part) => part is not null && IsValidNonThoughtTextPart(part);

    /// <summary><c>isValidContentPart</c>: an empty non-thought text part (without a call) is invalid.</summary>
    public static bool IsValidContentPart(Part part) =>
        !(part.Thought != true
            && string.IsNullOrEmpty(part.ThoughtSignature)
            && part.Text is { Length: 0 }
            && part.FunctionCall is null);

    /// <summary><c>isValidContent</c>: has parts, none of them empty or invalid.</summary>
    public static bool IsValidContent(Content content)
    {
        if (content.Parts is not { Count: > 0 } parts)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part is null || IsEmptyPart(part) || !IsValidContentPart(part))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>JS <c>Object.keys(part).length === 0</c>: a part with no field set.</summary>
    private static bool IsEmptyPart(Part part) =>
        part.Text is null
        && part.Thought is null
        && part.ThoughtSignature is null
        && part.FunctionCall is null
        && part.FunctionResponse is null
        && part.InlineData is null
        && part.PartMetadata is null;

    /// <summary><c>isValidResponse</c> (<c>llm-chat.ts:1643-1658</c>): usage-only and finish-only chunks count as valid.</summary>
    public static bool IsValidResponse(GenerateContentResponse response)
    {
        if (response.UsageMetadata is not null)
        {
            return true;
        }

        if (response.Candidates is not { Count: > 0 } candidates)
        {
            return false;
        }

        if (candidates.Any(candidate => !string.IsNullOrEmpty(candidate.FinishReason)))
        {
            return true;
        }

        return candidates[0].Content is { } content && IsValidContent(content);
    }

    /// <summary><c>hasCandidateOutput</c>: some candidate has a finish reason or at least one part.</summary>
    public static bool HasCandidateOutput(GenerateContentResponse response) =>
        response.Candidates?.Any(c => !string.IsNullOrEmpty(c.FinishReason) || (c.Content?.Parts?.Count ?? 0) > 0) == true;

    /// <summary>
    /// <c>hasNonThoughtCandidateParts</c>: the chunk carries model output beyond ephemeral reasoning. A failed attempt that
    /// produced only thought parts persists nothing, which is what makes a replay after thinking-only output safe (#7832).
    /// </summary>
    public static bool HasNonThoughtCandidateParts(GenerateContentResponse response) =>
        response.Candidates?.Any(c => c.Content?.Parts?.Any(p => p.Thought != true) == true) == true;

    /// <summary>The text of every plain (non-thought, text-only) part, concatenated.</summary>
    public static string GetPlainTextFromParts(IEnumerable<Part>? parts)
    {
        var builder = new StringBuilder();
        foreach (var part in parts ?? [])
        {
            if (IsPlainTextPart(part))
            {
                builder.Append(part.Text);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// <c>dropDanglingUnsignedTrailingThought</c>: a thought episode flushed while still incomplete (the stream was cut
    /// before its terminating signature) must not precede a tool call; trailing-only by design.
    /// </summary>
    public static void DropDanglingUnsignedTrailingThought(List<Part> parts, bool hasToolCall)
    {
        if (!hasToolCall || parts.Count == 0)
        {
            return;
        }

        var last = parts[^1];
        if (last.Thought == true && !string.IsNullOrEmpty(last.Text) && string.IsNullOrEmpty(last.ThoughtSignature))
        {
            parts.RemoveAt(parts.Count - 1);
        }
    }

    /// <summary>
    /// <c>consolidateModelResponseParts</c>: folds the parts of every chunk of a response into history parts. Thought
    /// parts form episodes (text and signature fragments concatenated; a thought part with fresh text after a signed
    /// episode starts a new one); adjacent plain text parts are merged; invalid parts are dropped.
    /// </summary>
    public static List<Part> ConsolidateModelResponseParts(IEnumerable<Part> allModelParts)
    {
        // TODO(port): S-26 closing a thought episode at a complete Responses-API reasoning signature — skipped because the Responses API is not ported (S-24)
        var consolidated = new List<Part>();
        var openText = new StringBuilder();
        var openSignature = new StringBuilder();
        var hasOpenEpisode = false;

        void FlushThoughtEpisode()
        {
            if (!hasOpenEpisode)
            {
                return;
            }

            var text = openText.ToString();
            // A signature-only episode (no text) is kept: it is still potentially replayable.
            if (Utils.JsCompat.Trim(text).Length > 0 || openSignature.Length > 0)
            {
                consolidated.Add(new Part
                {
                    Text = text,
                    Thought = true,
                    ThoughtSignature = openSignature.Length > 0 ? openSignature.ToString() : null,
                });
            }

            openText.Clear();
            openSignature.Clear();
            hasOpenEpisode = false;
        }

        foreach (var part in allModelParts)
        {
            if (part.Thought == true)
            {
                var partText = part.Text ?? string.Empty;
                if (hasOpenEpisode && partText.Length > 0 && openText.Length > 0 && openSignature.Length > 0)
                {
                    FlushThoughtEpisode();
                }

                hasOpenEpisode = true;
                openText.Append(partText);
                if (!string.IsNullOrEmpty(part.ThoughtSignature))
                {
                    openSignature.Append(part.ThoughtSignature);
                }

                continue;
            }

            FlushThoughtEpisode();
            if (consolidated.Count > 0
                && consolidated[^1] is { Text: { Length: > 0 } lastText } lastPart
                && IsValidNonThoughtTextPart(lastPart)
                && IsValidNonThoughtTextPart(part))
            {
                consolidated[^1] = lastPart with { Text = lastText + part.Text };
            }
            else if (IsValidContentPart(part))
            {
                consolidated.Add(part);
            }
        }

        FlushThoughtEpisode();
        return consolidated;
    }

    /// <summary>
    /// <c>mergeDeliveredParts</c> (<c>llm-chat.ts:1252-1275</c>): folds the text a previous attempt already delivered back in
    /// front of the resumed remainder. The overlap de-duplication of upstream is not ported (S-41): the delivered text and
    /// the first plain text of the remainder are concatenated as they are.
    /// </summary>
    public static List<Part> MergeDeliveredParts(IReadOnlyList<Part> prefix, IReadOnlyList<Part> remainder)
    {
        if (prefix.Count == 0)
        {
            return [.. remainder];
        }

        var parts = new List<Part>(remainder);
        var textIndex = parts.FindIndex(p => IsPlainTextPart(p));
        var text = GetPlainTextFromParts(prefix);
        if (textIndex < 0)
        {
            DropDanglingUnsignedTrailingThought(parts, hasToolCall: true);
            var insertAt = parts.FindIndex(p => p.Thought != true);
            parts.Insert(insertAt < 0 ? parts.Count : insertAt, new Part { Text = text });
        }
        else
        {
            // TODO(port): S-41 recovery overlap de-dup (RECOVERY_OVERLAP_*) of the resumed text against the delivered tail — skipped because it is an output-quality refinement
            parts[textIndex] = parts[textIndex] with { Text = text + parts[textIndex].Text };
        }

        return parts;
    }

    /// <summary>
    /// <c>appendRecoveryContinuationParts</c> (<c>llm-chat.ts:1366-1409</c>): merges a recovery continuation's parts into the
    /// preceding model turn's parts; the continuation's first plain text is appended to the previous last plain text, and
    /// non-text parts that preceded it move ahead of the merged text. No overlap de-duplication (S-41).
    /// </summary>
    public static List<Part> AppendRecoveryContinuationParts(IReadOnlyList<Part>? previousParts, IReadOnlyList<Part>? continuationParts)
    {
        var merged = new List<Part>(previousParts ?? []);
        var next = new List<Part>(continuationParts ?? []);

        var previousTextIndex = merged.FindLastIndex(p => IsPlainTextPart(p));
        var continuationTextIndex = next.FindIndex(p => IsPlainTextPart(p));

        if (previousTextIndex >= 0 && continuationTextIndex >= 0)
        {
            var previousTextPart = merged[previousTextIndex];
            var continuationTextPart = next[continuationTextIndex];
            if (continuationTextPart.Text!.Length > 0)
            {
                merged[previousTextIndex] = previousTextPart with { Text = previousTextPart.Text + continuationTextPart.Text };
            }

            var leadingNonTextParts = next.GetRange(0, continuationTextIndex);
            next.RemoveRange(0, continuationTextIndex + 1);
            if (leadingNonTextParts.Count > 0)
            {
                merged.InsertRange(previousTextIndex, leadingNonTextParts);
            }
        }

        merged.AddRange(next);
        return merged;
    }
}
