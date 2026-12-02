namespace BeanCode.Harness.Core.Utils;

/// <summary>
/// Character-based token estimation (<c>utils/request-tokenizer/textTokenizer.ts</c>): ASCII text costs 0.25 tokens per
/// character, non-ASCII text 1.1 tokens per character (conservative for CJK and emoji). "Good enough" for guardrails and
/// for estimating reasoning tokens when a provider reports none; not a tokenizer.
/// </summary>
public static class TextTokenEstimator
{
    /// <summary>Units per token used by <see cref="EstimateTextTokenUnits"/> so streams accumulate without float drift.</summary>
    public const int TokenEstimateUnitsPerToken = 20;

    public static int EstimateTextTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var nonAscii = CountNonAsciiChars(text);
        if (nonAscii == 0)
        {
            return (int)Math.Ceiling(text.Length / 4.0);
        }

        var ascii = text.Length - nonAscii;
        return (int)Math.Ceiling((ascii / 4.0) + (nonAscii * 1.1));
    }

    /// <summary>20 units per token: 5 per ASCII character, 22 per non-ASCII character.</summary>
    public static long EstimateTextTokenUnits(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var nonAscii = CountNonAsciiChars(text);
        var ascii = text.Length - nonAscii;
        return ((long)ascii * 5) + ((long)nonAscii * 22);
    }

    private static int CountNonAsciiChars(string text)
    {
        var count = 0;
        foreach (var c in text)
        {
            if (c >= 128)
            {
                count++;
            }
        }

        return count;
    }
}
