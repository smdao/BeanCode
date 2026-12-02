using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>Constants of <c>core/openaiContentGenerator/constants.ts</c> (values verified against the pinned checkout).</summary>
public static class OpenAiConstants
{
    /// <summary>Request timeout (connect + first response), milliseconds (<c>DEFAULT_TIMEOUT</c>).</summary>
    public const int DefaultTimeoutMs = 120000;

    public const int DefaultStreamIdleTimeoutMs = StreamGuardSettings.DefaultStreamIdleTimeoutMs;

    public const int DefaultStreamMaxLifetimeMs = StreamGuardSettings.DefaultStreamMaxLifetimeMs;

    public const int MaxStreamGuardTimeoutMs = StreamGuardSettings.MaxStreamGuardTimeoutMs;

    public const string StreamIdleTimeoutEnvironmentVariable = StreamGuardSettings.IdleTimeoutEnvironmentVariable;

    public const string StreamMaxLifetimeEnvironmentVariable = StreamGuardSettings.MaxLifetimeEnvironmentVariable;

    /// <summary>Longest response-body prefix kept in a <see cref="NonSseResponseError"/> (<c>NON_SSE_BODY_PREFIX_LIMIT</c>).</summary>
    public const int NonSseBodyPrefixLimit = 512;

    public const int DefaultMaxRetries = 3;

    /// <summary>Environment variable names of <c>models/constants.ts:89-96</c> (plan A-14).</summary>
    public const string ApiKeyEnvironmentVariable = "OPENAI_API_KEY";

    public const string BaseUrlEnvironmentVariable = "OPENAI_BASE_URL";

    public const string ModelEnvironmentVariable = "OPENAI_MODEL";

    public const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";
}
