using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Genai;

public sealed record UsageMetadata
{
    public int? PromptTokenCount { get; init; }

    public int? CandidatesTokenCount { get; init; }

    public int? TotalTokenCount { get; init; }

    public int? CachedContentTokenCount { get; init; }

    public int? ThoughtsTokenCount { get; init; }
}

public sealed class Candidate
{
    public Content? Content { get; set; }

    public string? FinishReason { get; set; }

    public string? FinishMessage { get; set; }

    public int Index { get; set; }

    // TODO(port): S-10 Candidate.citationMetadata — skipped because citations are not ported (spec §1.2)
}

/// <summary>A model response or stream chunk (<c>GenerateContentResponse</c> of <c>@google/genai</c>).</summary>
public sealed class GenerateContentResponse
{
    public string? ResponseId { get; set; }

    public string? ModelVersion { get; set; }

    public string? CreateTime { get; set; }

    public List<Candidate>? Candidates { get; set; }

    public UsageMetadata? UsageMetadata { get; set; }

    /// <summary>
    /// The function calls of the first candidate, computed from its parts. Replaces upstream's
    /// <c>syncFunctionCallsField</c> (the genai SDK exposes <c>functionCalls</c> as a getter over the parts).
    /// The returned <see cref="FunctionCall"/> objects are the instances held by the parts.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<FunctionCall> FunctionCalls
    {
        get
        {
            var parts = Candidates is { Count: > 0 } ? Candidates[0].Content?.Parts : null;
            if (parts is null)
            {
                return [];
            }

            var calls = new List<FunctionCall>();
            foreach (var part in parts)
            {
                if (part.FunctionCall is not null)
                {
                    calls.Add(part.FunctionCall);
                }
            }

            return calls;
        }
    }
}
