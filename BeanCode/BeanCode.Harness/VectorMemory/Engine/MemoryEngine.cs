using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using Microsoft.Data.Sqlite;

namespace BeanCode.Harness.VectorMemory;

/// <summary>
/// Gets a command to the handler for its type and turns the memory file's problems into the Problem text of the result: a command never
/// throws because the file is unusable. The work runs on the thread pool, so a screen thread never waits for the database.
/// </summary>
internal sealed class MemoryEngine : IDisposable
{
	readonly Dictionary<Type, IMemoryHandler> _handlers;
	readonly MemoryContext _context;
	readonly CancellationTokenSource _lifetime = new();
	bool _disposed;

	public MemoryEngine(string dataPath, Func<ITextEmbedder?> embedder, VectorBackend backend, TimeProvider clock, Action<IMemoryEvent> publish)
	{
		_context = new MemoryContext(new NoteDatabase(dataPath), embedder, backend, clock, publish, StartReindex);
		IMemoryHandler[] handlers =
		[
			new SaveMemoryHandler(_context),
			new SearchMemoryHandler(_context),
			new ListMemoriesHandler(_context),
			new GetRecentMemoriesHandler(_context),
			new ForgetMemoryHandler(_context),
			new ReindexMemoryHandler(_context),
			new ImportLegacyNotesHandler(_context),
			new GetMemoryStatusHandler(_context),
		];
		_handlers = handlers.ToDictionary(h => h.CommandType);
	}

	/// <summary>Runs a command. Throws only <see cref="OperationCanceledException"/> (the caller cancelled, or the memory is being disposed) and <see cref="ObjectDisposedException"/>.</summary>
	public async Task<TResult> SendAsync<TResult>(IMemoryCommand<TResult> command, CancellationToken ct) where TResult : MemoryResult
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (!_handlers.TryGetValue(command.GetType(), out var handler))
			throw new ArgumentException($"There is no handler for {command.GetType().Name}.", nameof(command));
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
		try
		{
			var result = await Task.Run(() => handler.HandleAsync(command, linked.Token), linked.Token).ConfigureAwait(false);
			return (TResult)result;
		}
		catch (StoreUnavailableException ex)
		{
			return (TResult)handler.Failure(ex.Message);
		}
		catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
		{
			return (TResult)handler.Failure(StoreUnavailableException.Describe(ex.Message));
		}
	}

	/// <summary>Rebuilds the missing vectors in the background; whatever goes wrong is only that the rebuild does not happen.</summary>
	void StartReindex() => _ = Task.Run(async () =>
	{
		try
		{
			await SendAsync(new ReindexMemory(), _lifetime.Token).ConfigureAwait(false);
		}
		catch (Exception)
		{
			// A rebuild that fails or is cancelled leaves the notes as they were; the next start or the Rebuild button tries again.
		}
	});

	public void Dispose()
	{
		if (_disposed)
			return;
		_disposed = true;
		_lifetime.Cancel();
		_context.Database.Dispose();
		_lifetime.Dispose();
	}
}
