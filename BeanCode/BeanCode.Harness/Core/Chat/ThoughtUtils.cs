using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Chat;

/// <summary>Thought helpers (<c>utils/thoughtUtils.ts</c>).</summary>
public static class ThoughtUtils
{
    private const string StartDelimiter = "**";
    private const string EndDelimiter = "**";

    /// <summary>A thought part from an OpenAI-style <c>reasoning_content</c> delta; marked so its text is not parsed for a subject.</summary>
    public static Part CreateOpenAIReasoningThoughtPart(string text) =>
        new() { Text = text, Thought = true, IsOpenAiReasoningThought = true };

    public static bool IsOpenAIReasoningThoughtPart(Part part) => part.IsOpenAiReasoningThought;

    /// <summary>
    /// Parses a raw thought string into a <see cref="ThoughtSummary"/>. A bold <c>**subject**</c> is the
    /// subject; the rest is the description. Without a valid subject the whole text is the description.
    /// </summary>
    public static ThoughtSummary ParseThought(string rawText)
    {
        var startIndex = rawText.IndexOf(StartDelimiter, StringComparison.Ordinal);
        if (startIndex == -1)
        {
            return new ThoughtSummary(string.Empty, rawText);
        }

        var endIndex = rawText.IndexOf(EndDelimiter, startIndex + StartDelimiter.Length, StringComparison.Ordinal);
        if (endIndex == -1)
        {
            return new ThoughtSummary(string.Empty, rawText);
        }

        var subject = JsCompat.Trim(rawText.Substring(startIndex + StartDelimiter.Length, endIndex - startIndex - StartDelimiter.Length));

        // The description is everything before the start delimiter and after the end delimiter.
        var description = JsCompat.Trim(rawText[..startIndex] + rawText[(endIndex + EndDelimiter.Length)..]);

        return new ThoughtSummary(subject, description);
    }

    /// <summary>The text of a response's thought parts, joined as the model sent it.</summary>
    public static string GetThoughtText(GenerateContentResponse response) =>
        string.Concat(FirstCandidateParts(response).Where(part => part.Thought == true).Select(part => part.Text ?? string.Empty));

    /// <summary><paramref name="thoughtText"/> is the response's <see cref="GetThoughtText"/>, when already read.</summary>
    public static ThoughtSummary? GetThoughtSummary(GenerateContentResponse response, string? thoughtText = null)
    {
        thoughtText ??= GetThoughtText(response);
        if (thoughtText.Length == 0)
        {
            return null;
        }

        if (FirstCandidateParts(response).Any(part => part.Thought == true && IsOpenAIReasoningThoughtPart(part)))
        {
            return new ThoughtSummary(string.Empty, thoughtText);
        }

        return ParseThought(thoughtText);
    }

    private static IReadOnlyList<Part> FirstCandidateParts(GenerateContentResponse response) =>
        response.Candidates is { Count: > 0 } candidates ? candidates[0].Content?.Parts ?? [] : [];
}
