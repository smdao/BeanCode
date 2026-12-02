using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>What <see cref="ChunkReader.ExtractAsync"/> found: the notes (null when no part had anything relevant) and how many parts it read.</summary>
internal sealed record ChunkNotes(string? Text, int PartsRead, int PartsTotal);

/// <summary>
/// Reads a text that is too long for the model's window in pieces, so the main conversation never holds all of it: a tool-less call to the
/// same model takes the facts that help answer a question from each piece, and the notes are joined. Used for web pages and for long pastes.
/// </summary>
internal static class ChunkReader
{
	public const int ChunkChars = 2_500;
	public const int MaxAnswerChars = 1_200;

	/// <summary>Cuts the text into pieces of at most <paramref name="size"/> characters, at a blank line, a line end or a space when there is one in the second half of the piece.</summary>
	public static List<string> Split(string text, int size = ChunkChars)
	{
		List<string> chunks = [];
		var start = 0;
		while (start < text.Length)
		{
			var end = Math.Min(start + size, text.Length);
			if (end < text.Length)
			{
				var floor = start + size / 2;
				var cut = LastBreak(text, "\n\n", floor, end);
				if (cut < 0)
					cut = LastBreak(text, "\n", floor, end);
				if (cut < 0)
					cut = LastBreak(text, " ", floor, end);
				if (cut > start)
					end = cut;
			}
			chunks.Add(text[start..end]);
			start = end;
		}
		return chunks;

		// The position just after the last occurrence of the separator that ends inside [floor, end], or -1.
		static int LastBreak(string text, string separator, int floor, int end)
		{
			var at = text.LastIndexOf(separator, end - 1, end - floor, StringComparison.Ordinal);
			return at < 0 ? -1 : at + separator.Length;
		}
	}

	/// <summary>
	/// Each helper-model call takes seconds on device, so only the pieces most likely to answer the question are read: the first (title and lead)
	/// plus those sharing the most words with the question, kept in text order. When no piece shares a word with the question (a general
	/// "summarize"), the pieces are spread evenly over the text instead.
	/// </summary>
	public static IReadOnlyList<string> Select(IReadOnlyList<string> chunks, string question, int maxChunks)
	{
		if (chunks.Count <= maxChunks || maxChunks < 1)
			return chunks;
		if (maxChunks == 1)
			return [chunks[0]];

		var terms = question.ToLowerInvariant()
			.Split([' ', ',', '.', '?', '!', ':', ';', '"', '\'', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
			.Where(w => w.Length > 2)
			.Distinct()
			.ToList();
		var scored = chunks
			.Select((chunk, index) => (Index: index, Score: terms.Sum(t => CountOccurrences(chunk, t))))
			.Where(c => c.Index > 0)
			.ToList();
		IEnumerable<int> picked = scored.Any(c => c.Score > 0)
			? scored.OrderByDescending(c => c.Score).Take(maxChunks - 1).Select(c => c.Index)
			: Enumerable.Range(1, maxChunks - 1).Select(i => i * (chunks.Count - 1) / (maxChunks - 1));
		return [.. picked.Prepend(0).Distinct().Order().Select(i => chunks[i])];

		static int CountOccurrences(string chunk, string term)
		{
			var count = 0;
			for (var at = chunk.IndexOf(term, StringComparison.OrdinalIgnoreCase); at >= 0; at = chunk.IndexOf(term, at + term.Length, StringComparison.OrdinalIgnoreCase))
				count++;
			return count;
		}
	}

	/// <summary>
	/// Takes the facts that help answer <paramref name="question"/> from at most <paramref name="maxChunks"/> pieces of the text, and joins them
	/// into notes of at most <see cref="MaxAnswerChars"/> characters (one more model call shortens them when they are longer). Throws when the model fails.
	/// </summary>
	/// <param name="where">How the progress text names the text, for example "on page".</param>
	/// <param name="progress">Told what is being read, or null.</param>
	public static async Task<ChunkNotes> ExtractAsync(IChatClient model, AgentOptions options, string text, string question, int maxChunks,
		string where, Action<string>? progress, CancellationToken ct)
	{
		var all = Split(text);
		var chunks = Select(all, question, maxChunks);
		List<string> notes = [];
		for (var i = 0; i < chunks.Count; i++)
		{
			progress?.Invoke($"Model is reading part {i + 1} of {chunks.Count} ({text.Length:N0} chars {where})");
			var prompt = $"""
				Extract only the facts from the text below that help answer the question. Use short bullet points.
				If nothing in the text is relevant, reply exactly: NONE

				Question: {question}

				Text:
				{chunks[i]}
				""";
			var response = await model.GetResponseAsync(prompt, options.NewChatOptions(300), ct).ConfigureAwait(false);
			var note = response.Text.Trim();
			if (note.Length > 0 && !note.TrimStart('-', '*', '•', ' ').StartsWith("NONE", StringComparison.OrdinalIgnoreCase))
				notes.Add(note);
		}

		if (notes.Count == 0)
			return new ChunkNotes(null, chunks.Count, all.Count);

		var combined = string.Join("\n", notes);
		if (combined.Length <= MaxAnswerChars)
			return new ChunkNotes(combined, chunks.Count, all.Count);

		progress?.Invoke($"Model is combining notes from {notes.Count} parts");
		var merge = await model.GetResponseAsync(
			$"Combine these notes into one concise answer to the question \"{question}\". At most 150 words. Keep numbers and dates exact.\n\n{combined}",
			options.NewChatOptions(350),
			ct).ConfigureAwait(false);
		var merged = merge.Text.Trim();
		return new ChunkNotes(merged.Length > MaxAnswerChars ? merged[..MaxAnswerChars] + "…" : merged, chunks.Count, all.Count);
	}
}
