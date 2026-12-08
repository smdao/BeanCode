using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// The OpenAI-compatible <see cref="IContentGenerator"/> (<c>openaiContentGenerator.ts</c>): chat completions over HTTP, with
/// streaming, tool calls, reasoning content, usage and the stream guards.
/// </summary>
/// <remarks>
/// <para>
/// Pass an <see cref="HttpClient"/> configured with <c>Timeout = Timeout.InfiniteTimeSpan</c> (the generator applies its own
/// request timeout and stream guards) and, if the handler is under your control, <c>AllowAutoRedirect = false</c> so a redirect
/// can never carry a credential to another host. HTTP lives here, in Providers; Core never references <c>System.Net.Http</c>.
/// </para>
/// <para>
/// The stream returned by <see cref="GenerateContentStreamAsync"/> owns the response: enumerate it to completion or dispose the
/// enumerator, which aborts the request and releases the connection.
/// </para>
/// </remarks>
public sealed class OpenAiContentGenerator : IContentGenerator
{
    // TODO(port): S-24 the OpenAI Responses API and the Anthropic adapter (other IContentGenerator implementations) — skipped because they are Phase 2

    private readonly ContentGenerationPipeline _pipeline;

    /// <param name="http">The client; the caller owns and disposes it.</param>
    /// <param name="options">See <see cref="OpenAiGeneratorOptions"/>; validated here (a missing key off loopback throws).</param>
    /// <param name="idFactory">Fallback ids for tool calls without one; defaults to <c>call_{timestamp}_{random}</c>.</param>
    /// <param name="timeProvider">Clock and timers for the request timeout and the stream guards (tests inject a manual one).</param>
    public OpenAiContentGenerator(HttpClient http, OpenAiGeneratorOptions options, Func<string>? idFactory = null, TimeProvider? timeProvider = null)
    {
        _pipeline = new ContentGenerationPipeline(http, options, idFactory, timeProvider);
    }

    public Task<GenerateContentResponse> GenerateContentAsync(
        GenerateContentParameters request,
        string userPromptId,
        CancellationToken cancellationToken) =>
        _pipeline.ExecuteAsync(request, userPromptId, cancellationToken);

    public Task<IAsyncEnumerable<GenerateContentResponse>> GenerateContentStreamAsync(
        GenerateContentParameters request,
        string userPromptId,
        CancellationToken cancellationToken) =>
        _pipeline.ExecuteStreamAsync(request, userPromptId, cancellationToken);
}
