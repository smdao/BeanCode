using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using Microsoft.Extensions.AI;
namespace BeanCode.Sdk;

/// <summary>What a text is embedded for. Some models, such as the e5 family, want a different prefix for a question than for a stored note.</summary>
public enum EmbedKind
{
	/// <summary>The text is a search question.</summary>
	Query,

	/// <summary>The text is a note that is saved to be found later.</summary>
	Passage,
}

/// <summary>
/// Turns a text into a vector of numbers so notes can be found by meaning. The app supplies one with
/// <see cref="AgentClientOptions.Embedder"/>; without it, notes are found by words only.
/// </summary>
public interface ITextEmbedder
{
	/// <summary>Names the model. Vectors of different models are never compared: when this changes, every saved note is embedded again.</summary>
	string ModelId { get; }

	/// <summary>The lowest cosine similarity (0 to 1) at which two texts still count as related.</summary>
	double MinSimilarity { get; }

	/// <summary>From this cosine similarity on, two notes are treated as the same fact and the new one replaces the old one.</summary>
	double DuplicateSimilarity { get; }

	/// <summary>
	/// The vector of <paramref name="text"/>: always the same length for one <see cref="ModelId"/>. Null when the model is not available
	/// (not installed yet, or it failed to load). It may also throw; the memory treats a throw like null, except for cancellation.
	/// </summary>
	/// <param name="text">The text to embed.</param>
	/// <param name="kind">Whether the text is a question or a note.</param>
	/// <param name="ct">Stops the work when cancelled.</param>
	/// <returns>The vector, or null when no model is available.</returns>
	Task<float[]?> EmbedAsync(string text, EmbedKind kind, CancellationToken ct = default);
}
