using System.Globalization;

namespace BeanCode.Harness.Core.Utils;

/// <summary>Environment-variable helpers (<c>utils/env.ts</c>).</summary>
public static class EnvUtils
{
    /// <summary>The largest integer JavaScript represents exactly (<c>Number.MAX_SAFE_INTEGER</c>).</summary>
    private const long MaxSafeInteger = 9_007_199_254_740_991;

    /// <summary>
    /// <c>parsePositiveIntegerEnv</c>: a trimmed string of ASCII digits (JS <c>/^\d+$/</c>) that is a positive safe integer; anything else
    /// (absent, empty, <c>2abc</c>, <c>0</c>, <c>-3</c>, <c>1.5</c>, a number past 2^53 - 1) yields <paramref name="fallback"/>. A value
    /// above <see cref="int.MaxValue"/> is clamped to it (the callers size a <see cref="SemaphoreSlim"/> with the result; the limit is
    /// "unlimited" for every practical purpose either way).
    /// </summary>
    public static int ParsePositiveIntegerEnv(string? value, int fallback)
    {
        if (value is null)
        {
            return fallback;
        }

        var trimmed = JsCompat.Trim(value);
        if (trimmed.Length == 0)
        {
            return fallback;
        }

        foreach (var c in trimmed)
        {
            if (c is < '0' or > '9')
            {
                return fallback;
            }
        }

        if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0 || parsed > MaxSafeInteger)
        {
            return fallback;
        }

        return parsed > int.MaxValue ? int.MaxValue : (int)parsed;
    }
}
