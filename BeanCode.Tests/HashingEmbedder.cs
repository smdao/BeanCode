using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Text;

namespace BeanCode.Tests;

/// <summary>
/// A deterministic stand-in for a real embedding model: the words of a text (lower case) are hashed into a few dimensions and the vector is
/// scaled to length 1, so texts that share words are similar. It records what it was asked and can be told to return nothing or to fail.
/// </summary>
internal sealed class HashingEmbedder : ITextEmbedder
{
	readonly object _gate = new();
	readonly List<(EmbedKind Kind, string Text)> _calls = [];

	public string ModelId { get; set; } = "hash-64";

	public double MinSimilarity { get; set; } = 0.5;

	public double DuplicateSimilarity { get; set; } = 0.9;

	/// <summary>The length of the vectors.</summary>
	public int Dimensions { get; set; } = 64;

	/// <summary>Answer null for every text, as a model that is not installed yet does.</summary>
	public bool ReturnNull { get; set; }

	/// <summary>Throw for every text, as a model that fails to run does.</summary>
	public bool Throw { get; set; }

	/// <summary>Chooses the vector of a text, for tests that need an exact similarity. Null from it means "hash the words".</summary>
	public Func<string, EmbedKind, float[]?>? Override { get; set; }

	/// <summary>Every call so far, in order.</summary>
	public IReadOnlyList<(EmbedKind Kind, string Text)> Calls
	{
		get
		{
			lock (_gate)
				return [.. _calls];
		}
	}

	public Task<float[]?> EmbedAsync(string text, EmbedKind kind, CancellationToken ct = default)
	{
		ct.ThrowIfCancellationRequested();
		lock (_gate)
			_calls.Add((kind, text));
		if (Throw)
			throw new InvalidOperationException("The fake model failed.");
		if (ReturnNull)
			return Task.FromResult<float[]?>(null);
		return Task.FromResult<float[]?>(Override?.Invoke(text, kind) ?? Hash(text));
	}

	/// <summary>The vector of a text: one count per hashed word, scaled to length 1.</summary>
	public float[] Hash(string text)
	{
		var vector = new float[Dimensions];
		foreach (var word in Words(text))
			vector[(int)(Fnv(word) % (uint)Dimensions)] += 1;
		var length = MathF.Sqrt(vector.Sum(v => v * v));
		if (length > 0)
			for (var i = 0; i < vector.Length; i++)
				vector[i] /= length;
		return vector;
	}

	static IEnumerable<string> Words(string text) =>
		text.ToLowerInvariant().Split(' ', ',', '.', '?', '!', ':', ';', '\n', '\t').Where(w => w.Length > 0);

	static uint Fnv(string word)
	{
		var hash = 2166136261u;
		foreach (var b in Encoding.UTF8.GetBytes(word))
			hash = (hash ^ b) * 16777619u;
		return hash;
	}
}
