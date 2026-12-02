using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>
/// Saves a note. The note is embedded first, outside the database lock, because the model may take a while. Then, in one transaction, an exact
/// repeat or a near-duplicate is replaced, a related note is named, and the note and its vector are written together.
/// </summary>
internal sealed class SaveMemoryHandler(MemoryContext context) : MemoryCommandHandler<SaveMemory, SaveResult>(context)
{
	const string NothingToSave = "Nothing to save.";

	/// <summary>What the transaction produced, to answer and publish once the lock is released.</summary>
	sealed record Saved(SaveResult Result, IMemoryEvent Event, bool ReindexNeeded);

	protected override async Task<SaveResult> Handle(SaveMemory command, CancellationToken ct)
	{
		var text = NoteText.Normalize(command.Text ?? "");
		if (text.Length == 0)
			return Fail(NothingToSave);

		var embedder = Context.Embedder;
		var vector = embedder is null ? null : await Context.TryEmbedAsync(embedder, text, EmbedKind.Passage, ct).ConfigureAwait(false);
		ct.ThrowIfCancellationRequested();

		var saved = Context.Database.Locked(database => Write(database, text, embedder, vector));
		Context.Publish(saved.Event);
		if (saved.ReindexNeeded)
			Context.StartReindex();
		return saved.Result;
	}

	protected override SaveResult Fail(string problem) => new(0, false, null) { Problem = problem };

	Saved Write(NoteDatabase database, string text, ITextEmbedder? embedder, float[]? vector)
	{
		var hash = NoteText.Hash(text);
		var withVector = embedder is not null && vector is not null;
		// The store is chosen before the transaction starts: choosing may load a native library into the connection.
		var store = withVector || database.HasEmbedded() ? Context.Vectors : null;
		var reindex = withVector && Context.Binding.Apply(store!, embedder!.ModelId, vector!.Length);

		return database.InTransaction(() =>
		{
			var replaced = database.FindByHash(hash);
			NoteRow? related = null;
			var relatedScore = 0.0;
			if (replaced is null && withVector && store!.Nearest(vector!, 1) is [{ } nearest] && database.Find(nearest.Id) is { } neighbour)
			{
				if (nearest.Similarity >= embedder!.DuplicateSimilarity)
					replaced = neighbour;
				else if (nearest.Similarity >= embedder.MinSimilarity)
				{
					related = neighbour;
					relatedScore = nearest.Similarity;
				}
			}

			// A replaced note leaves with its vector; the new note takes the end of the list, so it is the newest.
			if (replaced is { } old)
			{
				database.Delete(old.Id);
				if (old.Embedded)
					store!.Delete(old.Id);
			}
			var created = new NoteRow(0, text, Context.NowUtc, withVector);
			var id = database.Insert(text, hash, created.CreatedUtc, withVector);
			if (withVector)
			{
				store!.EnsureTable(vector!.Length);
				store.Put(id, vector);
			}

			var count = database.Count();
			var note = MemoryContext.ToHit(created with { Id = id }, database.NumberOf(id), 0);
			var relatedHit = related is { } row ? MemoryContext.ToHit(row, database.NumberOf(row.Id), relatedScore) : null;
			IMemoryEvent memoryEvent = replaced is null ? new MemorySaved(note, count) : new MemoryUpdated(note, count);
			return new Saved(new SaveResult(count, replaced is not null, relatedHit), memoryEvent, reindex);
		});
	}
}
