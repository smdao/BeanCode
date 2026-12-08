using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>
/// Finds notes: first those that contain a word of the query, oldest first; then, when an embedder is plugged in and the saved vectors come
/// from its model, the nearest notes by meaning that are close enough, best first.
/// </summary>
internal sealed class SearchMemoryHandler(MemoryContext context) : MemoryCommandHandler<SearchMemory, MemoryHits>(context)
{
	protected override async Task<MemoryHits> Handle(SearchMemory command, CancellationToken ct)
	{
		var query = command.Query?.Trim() ?? "";
		var words = NoteText.Words(query);
		// No words to look for means every note is returned, so nothing is embedded.
		var embedder = words.Count == 0 ? null : Context.Embedder;
		var vector = embedder is null ? null : await Context.TryEmbedAsync(embedder, query, EmbedKind.Query, ct).ConfigureAwait(false);
		ct.ThrowIfCancellationRequested();

		return Context.Database.Locked(database => Search(database, words, embedder, vector, Math.Max(1, command.Limit)));
	}

	protected override MemoryHits Fail(string problem) => new([], 0) { Problem = problem };

	MemoryHits Search(NoteDatabase database, IReadOnlyList<string> words, ITextEmbedder? embedder, float[]? vector, int limit)
	{
		var notes = database.ReadAll();
		if (words.Count == 0)
			return new MemoryHits([.. notes.Select((note, index) => MemoryContext.ToHit(note, index + 1, 0))], notes.Count);

		var hits = new List<MemoryHit>();
		var included = new HashSet<long>();
		for (var i = 0; i < notes.Count; i++)
		{
			if (NoteText.ContainsAny(notes[i].Text, words))
			{
				hits.Add(MemoryContext.ToHit(notes[i], i + 1, 0));
				included.Add(notes[i].Id);
			}
		}

		// Vectors of another model are never compared, so a model that has not been rebuilt for yet adds nothing.
		if (embedder is not null && vector is not null && Context.Binding.Check(embedder.ModelId, vector.Length) == BindingState.Bound)
		{
			var numbers = notes.Select((note, index) => (note, index)).ToDictionary(x => x.note.Id);
			foreach (var match in Context.Vectors.Nearest(vector, limit).Where(m => m.Similarity >= embedder.MinSimilarity))
			{
				if (numbers.TryGetValue(match.Id, out var found) && included.Add(match.Id))
					hits.Add(MemoryContext.ToHit(found.note, found.index + 1, match.Similarity));
			}
		}
		return new MemoryHits(hits, notes.Count);
	}
}
