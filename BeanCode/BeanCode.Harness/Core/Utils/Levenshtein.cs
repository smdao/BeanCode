namespace BeanCode.Harness.Core.Utils;

/// <summary>Edit distance between two strings (the <c>fast-levenshtein</c> package upstream; plan A-04: hand-written).</summary>
public static class Levenshtein
{
    /// <summary>
    /// The number of single-character insertions, deletions and substitutions that turn <paramref name="a"/> into
    /// <paramref name="b"/>, counted over UTF-16 code units like the JS package. Two rows of memory; the inputs are tool names,
    /// but the loop is quadratic, so callers feeding model text should bound the length first.
    /// </summary>
    public static int Distance(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Length == 0)
        {
            return b.Length;
        }

        if (b.Length == 0)
        {
            return a.Length;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
