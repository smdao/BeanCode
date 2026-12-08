using System.Text.RegularExpressions;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// Removes secrets from text that may reach an exception message, a log or test output (plan A-14, trap T-10): the API key,
/// custom header values, <c>Bearer</c> tokens, and credentials embedded in URLs (<c>redactProxyCredentials</c> upstream).
/// </summary>
public sealed class SecretRedactor
{
    public const string Mask = "[REDACTED]";

    // Fixed patterns, ECMAScript/ASCII semantics with a timeout: the input is provider-controlled text.
    private static readonly Regex Bearer = new(
        @"(?i)\bBearer\s+[A-Za-z0-9._~+/=\-]+",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex AuthorizationHeader = new(
        @"(?i)\b(authorization|proxy-authorization|x-api-key|api-key)([""']?\s*[:=]\s*[""']?)(?:(?:basic|bearer)\s+)?[^\s,;""']+",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex UrlCredentials = new(
        @"(?<=://)[^/?#@\s]+:[^/?#@\s]*@",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private readonly List<string> _secrets;

    public SecretRedactor(IEnumerable<string?> secrets)
    {
        // Longest first, so a secret that contains another is masked whole. Very short values are skipped: masking a
        // 1-2 character "secret" would garble every message without protecting anything.
        _secrets = [.. secrets.Where(s => !string.IsNullOrEmpty(s) && s.Length >= 4).Select(s => s!).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length)];
    }

    public static SecretRedactor None { get; } = new([]);

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var result = text;
        foreach (var secret in _secrets)
        {
            result = result.Replace(secret, Mask, StringComparison.Ordinal);
        }

        return RedactPatterns(result);
    }

    /// <summary>Redacts the credentials embedded in a URL (<c>https://user:pass@host</c>).</summary>
    public static string RedactUrlCredentials(string? url) => RedactPatterns(url ?? string.Empty);

    private static string RedactPatterns(string text)
    {
        try
        {
            text = AuthorizationHeader.Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + Mask);
            text = Bearer.Replace(text, "Bearer " + Mask);
            text = UrlCredentials.Replace(text, Mask + "@");
        }
        catch (RegexMatchTimeoutException)
        {
            // A hostile body that defeats the patterns must not leak: drop the text rather than return it unredacted.
            return Mask;
        }

        return text;
    }
}
