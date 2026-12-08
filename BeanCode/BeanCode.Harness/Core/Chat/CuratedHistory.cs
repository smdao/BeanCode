using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Chat;

/// <summary>History validation and the curated projection (<c>llm-chat.ts:1847-1958</c>).</summary>
public static class CuratedHistory
{
    /// <summary><c>validateHistory</c>: every entry must have the role <c>user</c> or <c>model</c>.</summary>
    /// <exception cref="ArgumentException">An entry has another role.</exception>
    public static void ValidateHistory(IEnumerable<Content> history)
    {
        foreach (var content in history)
        {
            if (content.Role is not ("user" or "model"))
            {
                throw new ArgumentException($"Role must be user or model, but got {content.Role}.", nameof(history));
            }
        }
    }

    /// <summary>
    /// <c>extractCuratedHistory</c>: the valid turns of a comprehensive history. The model may produce invalid or empty
    /// contents (safety filters, recitation); a run of consecutive model turns is kept only when every turn in it is valid,
    /// and adjacent user turns are merged, so later requests are accepted by the provider.
    /// </summary>
    public static List<Content> ExtractCuratedHistory(IReadOnlyList<Content> comprehensiveHistory)
    {
        var curated = new List<Content>();
        var length = comprehensiveHistory.Count;
        var i = 0;
        // TODO(port): S-46 filtering degraded "(request timeout)" placeholder turns out of the curated history — skipped because gateway fail-fast placeholders are not detected
        while (i < length)
        {
            if (comprehensiveHistory[i].Role == "user")
            {
                AppendCuratedContent(curated, comprehensiveHistory[i]);
                i++;
                continue;
            }

            var modelOutput = new List<Content>();
            var isValid = true;
            while (i < length && comprehensiveHistory[i].Role == "model")
            {
                modelOutput.Add(comprehensiveHistory[i]);
                if (isValid && !ModelResponseParts.IsValidContent(comprehensiveHistory[i]))
                {
                    isValid = false;
                }

                i++;
            }

            if (isValid)
            {
                curated.AddRange(modelOutput);
            }
        }

        return curated;
    }

    private static void AppendCuratedContent(List<Content> curated, Content content)
    {
        var lastIndex = curated.Count - 1;
        if (lastIndex >= 0 && content.Role == "user" && curated[lastIndex].Role == "user")
        {
            curated[lastIndex] = curated[lastIndex] with
            {
                Parts = [.. curated[lastIndex].Parts ?? [], .. content.Parts ?? []],
            };
            return;
        }

        curated.Add(content);
    }

    /// <summary>
    /// <c>stripThoughtPartsFromContent</c>: the content without thought parts, or <c>null</c> when nothing is left; a content
    /// without a parts list is returned unchanged.
    /// </summary>
    public static Content? StripThoughtParts(Content content)
    {
        if (content.Parts is null)
        {
            return content;
        }

        var parts = content.Parts.Where(p => p.Thought != true).ToList();
        return parts.Count == 0 ? null : content with { Parts = parts };
    }
}
