using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// The assistant's long-term notes: a SQLite file (<c>memory.db</c>) in the data folder, outside the workspace so the file tools cannot
/// overwrite it. Everything goes through commands (<see cref="SaveMemory"/>, <see cref="SearchMemory"/>…) sent with <see cref="SendAsync{TResult}"/>
/// and events that come back through <see cref="Published"/>. Notes are found by words, and also by meaning when
/// <see cref="AgentClientOptions.Embedder"/> is set. A damaged or unreadable file never breaks the agent: the commands answer with a
/// <see cref="MemoryResult.Problem"/> text.
/// </summary>
public sealed class MemoryHub : IDisposable
{
	readonly MemoryEngine _engine;

	/// <summary>
	/// Creates the hub for the notes in <paramref name="dataPath"/>. Nothing is read or created until the first command, so this never throws.
	/// </summary>
	/// <param name="dataPath">The data folder; the notes are in <c>memory.db</c> there.</param>
	/// <param name="embedder">Gives the embedder to use, or null for none. It is asked each time, so an embedder that becomes ready later is used at once.</param>
	public MemoryHub(string dataPath, Func<ITextEmbedder?> embedder) : this(dataPath, embedder, VectorBackend.Auto, TimeProvider.System)
	{
	}

	/// <summary>Creates the hub with a chosen vector store and clock, for tests.</summary>
	internal MemoryHub(string dataPath, Func<ITextEmbedder?> embedder, VectorBackend backend, TimeProvider clock)
	{
		_engine = new MemoryEngine(dataPath, embedder, backend, clock, Publish);
	}

	/// <summary>Raised after a command changed the notes, on any thread. A listener that throws does not fail the command or stop the other listeners.</summary>
	public event Action<IMemoryEvent>? Published;

	/// <summary>
	/// Runs a command. The answer carries a <see cref="MemoryResult.Problem"/> text instead of throwing when the notes cannot be reached or
	/// the embedder fails. It throws only <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled and
	/// <see cref="ObjectDisposedException"/> after <see cref="Dispose"/>.
	/// </summary>
	/// <typeparam name="TResult">The kind of answer the command gets.</typeparam>
	/// <param name="command">The command to run.</param>
	/// <param name="ct">Stops the work when cancelled.</param>
	/// <returns>The answer to the command.</returns>
	public Task<TResult> SendAsync<TResult>(IMemoryCommand<TResult> command, CancellationToken ct = default) where TResult : MemoryResult =>
		_engine.SendAsync(command, ct);

	/// <summary>Closes the notes file. A rebuild that is running stops.</summary>
	public void Dispose() => _engine.Dispose();

	/// <summary>Tells each listener on its own, so one that throws cannot stop the others.</summary>
	void Publish(IMemoryEvent memoryEvent)
	{
		if (Published is not { } listeners)
			return;
		foreach (var listener in listeners.GetInvocationList().Cast<Action<IMemoryEvent>>())
		{
			try
			{
				listener(memoryEvent);
			}
			catch (Exception)
			{
				// A listener's error must not fail the command that was already committed.
			}
		}
	}
}
