using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BeanCode.Harness.VectorMemory;

/// <summary>Small pure helpers on note text and vectors: normalizing, hashing, searching by words, and the byte form of a vector.</summary>
internal static class NoteText
{
	const int MinWordLength = 3;
	const int FloatSize = sizeof(float);
	static readonly char[] WordSeparators = [' ', ',', '.', '?', '!'];

	/// <summary>One line without leading or trailing spaces: line breaks become spaces.</summary>
	public static string Normalize(string text) => text.ReplaceLineEndings(" ").Trim();

	/// <summary>SHA-256 of the UTF-8 text. Two notes with the same text have the same hash.</summary>
	public static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

	/// <summary>The words of a search query that are worth looking for: longer than two characters.</summary>
	public static IReadOnlyList<string> Words(string? query) =>
		[.. (query ?? "").Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= MinWordLength)];

	/// <summary>True when the note contains any of the words, ignoring case (also for accented letters).</summary>
	public static bool ContainsAny(string text, IReadOnlyList<string> words) =>
		words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

	/// <summary>The text cut to <paramref name="max"/> characters, with an ellipsis when something was cut.</summary>
	public static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

	/// <summary>A vector as little-endian 32-bit floats, the form both vector stores keep.</summary>
	public static byte[] ToBytes(float[] vector)
	{
		var bytes = new byte[vector.Length * FloatSize];
		for (var i = 0; i < vector.Length; i++)
			BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * FloatSize), vector[i]);
		return bytes;
	}

	/// <summary>The vector in <paramref name="bytes"/>; null when the length is not a whole number of floats.</summary>
	public static float[]? ToVector(byte[] bytes)
	{
		if (bytes.Length % FloatSize != 0)
			return null;
		var vector = new float[bytes.Length / FloatSize];
		for (var i = 0; i < vector.Length; i++)
			vector[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * FloatSize));
		return vector;
	}

	/// <summary>Cosine similarity of two vectors; 0 when their lengths differ or one of them is empty or all zeros.</summary>
	public static double Cosine(float[] a, float[] b)
	{
		if (a.Length != b.Length || a.Length == 0)
			return 0;
		double dot = 0, na = 0, nb = 0;
		for (var i = 0; i < a.Length; i++)
		{
			dot += a[i] * b[i];
			na += a[i] * a[i];
			nb += b[i] * b[i];
		}
		return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
	}
}
