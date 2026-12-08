using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

internal static partial class AgentTools
{
	public static AIFunction CreateRemember(ToolServices services) => new ToolFunction(
		"remember",
		"Save a short fact or preference to long-term memory so it is available in future chats. Use it when the user asks you to remember something.",
		"""
		{"type":"object","properties":{
		 "note":{"type":"string","description":"One short, self-contained fact"}},
		 "required":["note"]}
		""",
		async (args, ct) =>
		{
			var note = args.Required("note").Trim();
			var saved = await services.Memory.SendAsync(new SaveMemory(note), ct);
			if (saved.Problem is { } problem)
				return problem;
			var confirmation = $"Saved to memory: \"{note}\" ({saved.Count} note{(saved.Count == 1 ? "" : "s")} in memory).";
			// A note on a similar subject was kept next to the new one; the model asks the user which one is right.
			return saved.Related is { } related
				? confirmation + $" A related note already exists (note {related.Number}): \"{Shorten(related.Text, RelatedNoteChars)}\". If it is outdated, ask the user whether to replace it; they can remove it with /memory forget {related.Number}."
				: confirmation;
		});

	public static AIFunction CreateRecall(ToolServices services) => new ToolFunction(
		"recall",
		"Look up facts and preferences saved with remember in earlier chats, by meaning or by words. Use it when the user refers to something they told you before.",
		"""
		{"type":"object","properties":{
		 "query":{"type":"string","description":"Words to look for. Leave empty to get every note"}}}
		""",
		async (args, ct) =>
		{
			var query = args.String("query")?.Trim();
			await services.WaitForMemoryAsync(ct);
			var found = await services.Memory.SendAsync(new SearchMemory(query), ct);
			if (found.Problem is { } problem)
				return problem;
			if (found.Total == 0)
				return "Memory is empty. Nothing has been saved with remember yet.";
			if (found.Hits.Count == 0)
				return $"No saved notes match \"{query}\". Memory has {found.Total} note(s); call recall with an empty query to see them all.";
			if (found.Hits.Count == 1)
				return $"1 saved note(s):\n{found.Hits[0].Line}";
			// Newest first, so a note that corrects an older one comes first.
			return FormatSeveralNotes([.. found.Hits.OrderByDescending(h => h.Number).Select(h => h.Line)], services.MaxResultChars);
		});

	/// <summary>
	/// The answer for several notes, newest first, ending with the hint that the newest one is correct. When the result would be longer than
	/// <paramref name="maxChars"/> the oldest notes are left out (the count in the first line is the number shown), so the generic cut of a
	/// long result never takes the hint away.
	/// </summary>
	static string FormatSeveralNotes(IReadOnlyList<string> newestFirst, int? maxChars)
	{
		var shown = newestFirst.Count;
		if (maxChars is { } max)
		{
			// What always stays: the hint with the line break before it, and the line break after the first line.
			var budget = max - NewestNoteWins.Length - 1 - 1;
			var used = 0;
			shown = 0;
			foreach (var line in newestFirst)
			{
				var next = used + line.Length + (shown > 0 ? 1 : 0);
				if (shown > 0 && HeaderLength(shown + 1) + next > budget)
					break;
				used = next;
				shown++;
			}
		}
		return $"{HeaderOf(shown)}\n{string.Join("\n", newestFirst.Take(shown))}\n{NewestNoteWins}";
	}

	static string HeaderOf(int count) => $"{count} saved note(s):";

	static int HeaderLength(int count) => HeaderOf(count).Length;

	static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
