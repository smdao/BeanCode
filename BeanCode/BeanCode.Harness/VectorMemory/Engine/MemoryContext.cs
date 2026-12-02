using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>What every command handler shares: the database, the embedder, the clock, the way to publish events and the single-flight flag of the rebuild.</summary>
internal sealed class MemoryContext
{
	readonly Func<ITextEmbedder?> _embedder;
	readonly VectorBackend _backend;
	readonly Action<IMemoryEvent> _publish;
	readonly Action _startReindex;
	IVectorStore? _vectors;
	int _reindexing;

	public MemoryContext(NoteDatabase database, Func<ITextEmbedder?> embedder, VectorBackend backend, TimeProvider clock, Action<IMemoryEvent> publish, Action startReindex)
	{
		Database = database;
		Binding = new ModelBinding(database);
		Clock = clock;
		_embedder = embedder;
		_backend = backend;
		_publish = publish;
		_startReindex = startReindex;
	}

	public NoteDatabase Database { get; }

	public ModelBinding Binding { get; }

	public TimeProvider Clock { get; }

	/// <summary>The embedder that is plugged in now, or null. Read each time, so a model that becomes ready later is used without a restart.</summary>
	public ITextEmbedder? Embedder => _embedder();

	/// <summary>The current time as Unix seconds (UTC), which is how notes are dated.</summary>
	public long NowUtc => Clock.GetUtcNow().ToUnixTimeSeconds();

	/// <summary>
	/// The vector store, chosen when it is first asked for. Ask for it inside <see cref="NoteDatabase.Locked{T}"/> and before a transaction
	/// starts, because choosing may load the sqlite-vec library into the connection.
	/// </summary>
	public IVectorStore Vectors => _vectors ??= VectorStoreFactory.Create(Database, _backend);

	/// <summary>The store's name for the status: the real one once chosen, otherwise what would be chosen.</summary>
	public string VectorStoreName =>
		_vectors?.Name ?? (_backend != VectorBackend.Blob && VectorStoreFactory.IsSqliteVecAvailable() ? SqliteVecStore.StoreName : SqliteBlobStore.StoreName);

	/// <summary>True while a rebuild of vectors runs.</summary>
	public bool IsReindexing => Volatile.Read(ref _reindexing) == 1;

	/// <summary>Takes the right to rebuild. False when a rebuild is already running.</summary>
	public bool TryBeginReindex() => Interlocked.CompareExchange(ref _reindexing, 1, 0) == 0;

	/// <summary>Gives the right back.</summary>
	public void EndReindex() => Volatile.Write(ref _reindexing, 0);

	/// <summary>Starts a rebuild in the background. A rebuild that is already running makes it end at once.</summary>
	public void StartReindex() => _startReindex();

	/// <summary>Tells the listeners. Call it after the change was committed and the database lock was released.</summary>
	public void Publish(IMemoryEvent memoryEvent) => _publish(memoryEvent);

	/// <summary>
	/// Embeds a text. Null when there is no model or it failed: a note is then saved without a vector and found by words. A vector whose
	/// numbers are all zero (the pooling of a text with no usable token) counts as no vector, because the cosine to it is undefined; the note
	/// keeps <c>embedded = 0</c> and the next rebuild tries it again. Cancellation is the one exception that is not swallowed.
	/// </summary>
	public async Task<float[]?> TryEmbedAsync(ITextEmbedder embedder, string text, EmbedKind kind, CancellationToken ct)
	{
		try
		{
			var vector = await embedder.EmbedAsync(text, kind, ct).ConfigureAwait(false);
			return vector is { Length: > 0 } && vector.Any(number => number != 0) ? vector : null;
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception)
		{
			return null;
		}
	}

	/// <summary>A note for the caller, with its number (place in time order, from 1) and how well it matched.</summary>
	public static MemoryHit ToHit(NoteRow row, int number, double score) => new(row.Id, number, row.Text, row.CreatedAt, score);
}
