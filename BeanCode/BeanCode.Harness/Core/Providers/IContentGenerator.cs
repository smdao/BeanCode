using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Providers;

/// <summary>
/// The model backend (<c>core/contentGenerator.ts:40-52</c>). Lives in Core, not Providers, because
/// <c>LlmChat</c> consumes it (plan A-05); the OpenAI-compatible implementation lives in Providers.
/// </summary>
/// <remarks>
/// <see cref="GenerateContentStreamAsync"/> keeps the <c>Task&lt;IAsyncEnumerable&lt;T&gt;&gt;</c> shape (D-01):
/// the task completes when the HTTP stream is established, errors during iteration surface from
/// <c>MoveNextAsync</c>. <c>LlmChat</c>'s retry logic depends on that distinction.
/// </remarks>
public interface IContentGenerator
{
    Task<GenerateContentResponse> GenerateContentAsync(
        GenerateContentParameters request,
        string userPromptId,
        CancellationToken cancellationToken);

    Task<IAsyncEnumerable<GenerateContentResponse>> GenerateContentStreamAsync(
        GenerateContentParameters request,
        string userPromptId,
        CancellationToken cancellationToken);

    // TODO(port): S-25 IContentGenerator.embedContent — skipped because embeddings are not needed
}
