using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Chat;

/// <summary>Part helpers (<c>utils/partUtils.ts</c>).</summary>
public static class PartUtils
{
    /// <summary>
    /// The visible text of the first candidate: its non-thought, non-empty text parts joined; <c>null</c> when
    /// the response has no candidate content (<c>getResponseText</c>).
    /// </summary>
    public static string? GetResponseText(GenerateContentResponse response)
    {
        if (response.Candidates is { Count: > 0 } candidates
            && candidates[0].Content?.Parts is { Count: > 0 } parts)
        {
            return string.Concat(parts
                .Where(part => !string.IsNullOrEmpty(part.Text) && part.Thought != true)
                .Select(part => part.Text));
        }

        return null;
    }
}
