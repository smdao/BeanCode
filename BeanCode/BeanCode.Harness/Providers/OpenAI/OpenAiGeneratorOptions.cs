using System.Text;
using System.Text.Json.Nodes;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// Options of the OpenAI-compatible generator (the slice of upstream's <c>ContentGeneratorConfig</c> that Phase 1 reads).
/// </summary>
/// <remarks>
/// The API key and custom header values are secrets (plan A-14): <see cref="ToString"/> never prints them, and the
/// generator removes them from every message it produces.
/// </remarks>
public sealed record OpenAiGeneratorOptions
{
    /// <summary>The API root, for example <c>http://localhost:1234/v1</c>; <c>/chat/completions</c> is appended.</summary>
    public required string BaseUrl { get; init; }

    /// <summary>The configured model, used when a request names none.</summary>
    public required string Model { get; init; }

    /// <summary>
    /// The API key. Required unless <see cref="BaseUrl"/> points at a loopback host; with no key no
    /// <c>Authorization</c> header is sent.
    /// </summary>
    public string? ApiKey { get; init; }

    /// <summary>Connect + first-response timeout (<c>DEFAULT_TIMEOUT</c> 120 s). Disarmed once the response headers arrive; <c>&lt;= 0</c> disables it.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMilliseconds(OpenAiConstants.DefaultTimeoutMs);

    /// <summary>Stream inactivity timeout in ms (explicit value &gt; <c>BEANCODE_STREAM_IDLE_TIMEOUT_MS</c> &gt; 240000; <c>&lt;= 0</c> disables).</summary>
    public int? StreamIdleTimeoutMs { get; init; }

    /// <summary>Stream lifetime cap in ms (explicit value &gt; <c>BEANCODE_STREAM_MAX_LIFETIME_MS</c> &gt; 900000; <c>&lt;= 0</c> disables).</summary>
    public int? StreamMaxLifetimeMs { get; init; }

    /// <summary>Plan A-15: <see cref="ToolResultContentFormat.String"/> by default (LM Studio and old templates only read strings).</summary>
    public ToolResultContentFormat ToolResultContentFormat { get; init; } = ToolResultContentFormat.String;

    /// <summary>Upstream default true; inert while media is skipped (S-20).</summary>
    public bool SplitToolMedia { get; init; } = true;

    /// <summary>Parse <c>&lt;think&gt;</c> tags in content into thought parts (plan A-16; CLI <c>--tagged-thinking</c>).</summary>
    public bool TaggedThinkingTags { get; init; }

    /// <summary>
    /// Sampling parameters passed to the wire verbatim (<c>samplingParams</c>); when set they replace the request's
    /// temperature/top_p and the request's <c>max_tokens</c> only caps a configured one.
    /// </summary>
    public JsonObject? SamplingParams { get; init; }

    public IReadOnlyDictionary<string, string>? CustomHeaders { get; init; }

    public string UserAgent { get; init; } = "BeanCode.Harness";

    // Never print secrets (a record's default ToString prints every member).
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("BaseUrl = ").Append(SecretRedactor.RedactUrlCredentials(BaseUrl));
        builder.Append(", Model = ").Append(Model);
        builder.Append(", ApiKey = ").Append(string.IsNullOrEmpty(ApiKey) ? "<none>" : "<redacted>");
        builder.Append(", RequestTimeout = ").Append(RequestTimeout);
        builder.Append(", CustomHeaders = ").Append(CustomHeaders is { Count: > 0 } ? $"<{CustomHeaders.Count} redacted>" : "<none>");
        return true;
    }
}
