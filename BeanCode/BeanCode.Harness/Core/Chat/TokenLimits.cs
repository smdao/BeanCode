using System.Globalization;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// The output-token constants and helpers of <c>core/tokenLimits.ts</c> that the minimal chat needs. The window clamp
/// (<c>clampOutputTokensToWindow</c>) and the per-model catalog are not ported (S-40).
/// </summary>
public static class TokenLimits
{
    /// <summary><c>ESCALATED_MAX_TOKENS</c> (<c>tokenLimits.ts:20</c>).</summary>
    public const int EscalatedMaxTokens = 64_000;

    /// <summary><c>OUTPUT_TOKEN_CEILING</c>: the auto output request is never raised past this (<c>tokenLimits.ts:35</c>).</summary>
    public const int OutputTokenCeiling = EscalatedMaxTokens;

    /// <summary><c>DEFAULT_OUTPUT_TOKEN_LIMIT</c>: the output limit assumed for a model the catalog does not know.</summary>
    public const int DefaultOutputTokenLimit = 32_000;

    /// <summary>Environment variable that sets a user max-output-tokens ceiling.</summary>
    public const string MaxOutputTokensEnvironmentVariable = "BEANCODE_MAX_OUTPUT_TOKENS";

    /// <summary>
    /// <c>parsePositiveIntegerEnvValue</c>: a trimmed string of ASCII digits that is a positive safe integer
    /// (at most 2^53 - 1 upstream; the result here is an <see cref="int"/>, so larger values read as absent).
    /// </summary>
    public static int? ParsePositiveIntegerEnvValue(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        var trimmed = Utils.JsCompat.Trim(raw);
        if (trimmed.Length == 0)
        {
            return null;
        }

        foreach (var c in trimmed)
        {
            if (c is < '0' or > '9')
            {
                return null;
            }
        }

        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;
    }

    /// <summary>Reads <see cref="MaxOutputTokensEnvironmentVariable"/> through <see cref="ParsePositiveIntegerEnvValue"/>.</summary>
    public static int? ReadMaxOutputTokensFromEnvironment() =>
        ParsePositiveIntegerEnvValue(Environment.GetEnvironmentVariable(MaxOutputTokensEnvironmentVariable));
}
