using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>
/// Gives a vector to every note that has none: notes saved while the model was missing, and all notes after the model changed. Only one runs
/// at a time. Each note is embedded outside the database lock, and written only if it is still the same text.
/// </summary>
internal sealed class ReindexMemoryHandler(MemoryContext context) : MemoryCommandHandler<ReindexMemory, ReindexResult>(context)
{
	/// <summary>Notes read from the database at a time; a progress event follows each batch.</summary>
	const int BatchSize = 16;

	/// <summary>
	/// How many notes in a row may get no vector before the rebuild gives up. One note can get none for its own reasons (a text with no usable
	/// token embeds to zeros); several in a row mean the model is not there (yet).
	/// </summary>
	const int MaxConsecutiveMisses = 3;

	protected override async Task<ReindexResult> Handle(ReindexMemory command, CancellationToken ct)
	{
		if (Context.Embedder is not { } embedder || !Context.TryBeginReindex())
			return new ReindexResult(0);
		try
		{
			return await ReindexAsync(embedder, ct).ConfigureAwait(false);
		}
		finally
		{
			Context.EndReindex();
		}
	}

	protected override ReindexResult Fail(string problem) => new(0) { Problem = problem };

	async Task<ReindexResult> ReindexAsync(ITextEmbedder embedder, CancellationToken ct)
	{
		if (!await DropOldModelAsync(embedder, ct).ConfigureAwait(false))
			return new ReindexResult(0);

		var total = Context.Database.Locked(database => database.CountMissing());
		var done = 0;
		var embedded = 0;
		var lastId = 0L;
		var misses = 0;
		var stopped = false;
		while (!stopped)
		{
			ct.ThrowIfCancellationRequested();
			var batch = Context.Database.Locked(database => database.ReadMissing(lastId, BatchSize));
			if (batch.Count == 0)
				break;
			foreach (var note in batch)
			{
				ct.ThrowIfCancellationRequested();
				lastId = note.Id;
				var vector = await Context.TryEmbedAsync(embedder, note.Text, EmbedKind.Passage, ct).ConfigureAwait(false);
				if (vector is null)
				{
					// This note stays without a vector (embedded = 0, found by words); the next ones may still get one. Several misses in a row
					// mean the model is not there (yet): stop quietly.
					done++;
					if (++misses >= MaxConsecutiveMisses)
					{
						stopped = true;
						break;
					}
					continue;
				}
				misses = 0;
				if (Context.Database.Locked(database => Store(database, embedder, note, vector)))
					embedded++;
				done++;
			}
			Context.Publish(new MemoryReindexProgress(done, total));
		}

		Context.Publish(new MemoryReindexed(embedded, Context.Database.Locked(database => database.CountMissing())));
		return new ReindexResult(embedded);
	}

	/// <summary>
	/// A recorded model that is not the embedder's makes every saved vector worthless. That is settled before anything is counted, using the
	/// first note as a sample to learn the new vector length. False when the model gave no vector.
	/// </summary>
	async Task<bool> DropOldModelAsync(ITextEmbedder embedder, CancellationToken ct)
	{
		var sample = Context.Database.Locked(database =>
			database.GetMeta(NoteDatabase.ModelIdKey) is { } recorded && recorded != embedder.ModelId && database.IdOfNumber(1) is { } id ? database.Find(id) : null);
		if (sample is not { } first)
			return true;
		if (await Context.TryEmbedAsync(embedder, first.Text, EmbedKind.Passage, ct).ConfigureAwait(false) is not { } vector)
			return false;
		Context.Database.Locked(database => Context.Binding.Apply(Context.Vectors, embedder.ModelId, vector.Length));
		return true;
	}

	/// <summary>Writes the vector if the note is still there with the same text. False when it was changed or deleted meanwhile.</summary>
	bool Store(NoteDatabase database, ITextEmbedder embedder, NoteRow note, float[] vector)
	{
		var store = Context.Vectors;
		// A model that changes the length in the middle of a rebuild would wipe the vectors written so far; that note is left for later.
		if (Context.Binding.Check(embedder.ModelId, vector.Length) == BindingState.Rebind)
			return false;
		Context.Binding.Apply(store, embedder.ModelId, vector.Length);
		return database.InTransaction(() =>
		{
			if (database.Find(note.Id) is not { } current || current.Text != note.Text)
				return false;
			store.EnsureTable(vector.Length);
			store.Put(note.Id, vector);
			database.SetEmbedded(note.Id, true);
			return true;
		});
	}
}
