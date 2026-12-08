using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeanCode.Tests;

/// <summary>A clock the test moves by hand, so notes get known times.</summary>
internal sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
	readonly object _gate = new();
	DateTimeOffset _now = start;

	public override DateTimeOffset GetUtcNow()
	{
		lock (_gate)
			return _now;
	}

	public void Advance(TimeSpan by)
	{
		lock (_gate)
			_now += by;
	}
}

/// <summary>
/// An embedder that stops inside EmbedAsync until the test lets it go, so a test can look at the memory while a rebuild is half done. It
/// answers a fixed vector (or the one a function gives) and watches the cancellation token like a real model would.
/// </summary>
internal sealed class GateEmbedder : ITextEmbedder
{
	readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
	readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
	int _calls;

	public string ModelId { get; set; } = "gate-model";

	public double MinSimilarity => 0.5;

	public double DuplicateSimilarity => 0.9;

	public Func<string, float[]> Vector { get; set; } = _ => [1f, 0f, 0f];

	/// <summary>Completes when the first call is waiting at the gate.</summary>
	public Task Entered => _entered.Task;

	public int Calls => Volatile.Read(ref _calls);

	public void Release() => _release.TrySetResult();

	public async Task<float[]?> EmbedAsync(string text, EmbedKind kind, CancellationToken ct = default)
	{
		Interlocked.Increment(ref _calls);
		_entered.TrySetResult();
		await _release.Task.WaitAsync(ct);
		return Vector(text);
	}
}

/// <summary>
/// A memory hub on a temporary folder, with a fake clock, an embedder the test can swap, and a record of every event. Dispose closes the hub
/// first and then deletes the folder.
/// </summary>
internal sealed class MemoryRig : IDisposable
{
	/// <summary>Mid-January, far from any daylight saving change, so the local time of a note is stable.</summary>
	public static readonly DateTimeOffset Start = new(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);

	VectorBackend _backend;
	readonly object _gate = new();
	readonly List<IMemoryEvent> _events = [];
	bool _disposed;

	public MemoryRig(VectorBackend backend = VectorBackend.Blob, bool withEmbedder = true)
	{
		_backend = backend;
		Folder = Path.Combine(Path.GetTempPath(), "crewdaemon-vector-memory-test-" + Guid.NewGuid().ToString("N"));
		Clock = new FakeClock(Start);
		Embedder = withEmbedder ? new HashingEmbedder() : null;
		Hub = CreateHub();
	}

	public string Folder { get; }

	public string DatabasePath => Path.Combine(Folder, "memory.db");

	public string BackupPath => DatabasePath + ".bak";

	public FakeClock Clock { get; }

	/// <summary>The embedder the hub asks for. Null means none; swap it to simulate a model that appears, fails or changes.</summary>
	public ITextEmbedder? Embedder { get; set; }

	/// <summary>The embedder as the fake one; throws when another kind was set.</summary>
	public HashingEmbedder Hashing => (HashingEmbedder)Embedder!;

	public MemoryHub Hub { get; private set; }

	public IReadOnlyList<IMemoryEvent> Events
	{
		get
		{
			lock (_gate)
				return [.. _events];
		}
	}

	MemoryHub CreateHub()
	{
		var hub = new MemoryHub(Folder, () => Embedder, _backend, Clock);
		hub.Published += e =>
		{
			lock (_gate)
				_events.Add(e);
		};
		return hub;
	}

	/// <summary>Closes the hub and opens a new one on the same folder, as a restart of the app does. A backend can be given to change the vector store.</summary>
	public void Reopen(VectorBackend? backend = null)
	{
		Hub.Dispose();
		_backend = backend ?? _backend;
		Hub = CreateHub();
	}

	public Task<TResult> SendAsync<TResult>(IMemoryCommand<TResult> command, CancellationToken ct = default) where TResult : MemoryResult =>
		Hub.SendAsync(command, ct);

	/// <summary>Saves the notes in order, a minute apart.</summary>
	public async Task SaveAllAsync(params string[] texts)
	{
		foreach (var text in texts)
		{
			var saved = await Hub.SendAsync(new SaveMemory(text));
			Assert.Null(saved.Problem);
			Clock.Advance(TimeSpan.FromMinutes(1));
		}
	}

	/// <summary>The texts of all notes, oldest first.</summary>
	public async Task<List<string>> TextsAsync() => [.. (await Hub.SendAsync(new ListMemories())).Hits.Select(h => h.Text)];

	public Task<MemoryStatus> StatusAsync() => Hub.SendAsync(new GetMemoryStatus());

	/// <summary>Waits until no note is missing its vector and no rebuild runs.</summary>
	public Task WaitForIndexAsync() => EventuallyAsync(async () =>
	{
		var status = await StatusAsync();
		return status.Problem is null && status.MissingVectors == 0 && !status.Reindexing;
	}, "the vectors to be rebuilt");

	/// <summary>A second connection to the file, to look inside or to damage it the way a fault would.</summary>
	public SqliteConnection OpenSecond()
	{
		var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString());
		connection.Open();
		return connection;
	}

	public void Exec(string sql)
	{
		using var connection = OpenSecond();
		using var command = connection.CreateCommand();
		command.CommandText = sql;
		command.ExecuteNonQuery();
	}

	public long Scalar(string sql)
	{
		using var connection = OpenSecond();
		using var command = connection.CreateCommand();
		command.CommandText = sql;
		return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
	}

	/// <summary>Runs a query against any database file (the backup, for example).</summary>
	public static long ScalarOf(string file, string sql)
	{
		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
		connection.Open();
		using var command = connection.CreateCommand();
		command.CommandText = sql;
		return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
	}

	public static string TextOf(string file, string sql)
	{
		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
		connection.Open();
		using var command = connection.CreateCommand();
		command.CommandText = sql;
		return (string)command.ExecuteScalar()!;
	}

	/// <summary>Polls until the condition holds, or fails the test after the timeout.</summary>
	public static async Task EventuallyAsync(Func<Task<bool>> condition, string what, int timeoutMilliseconds = 15_000)
	{
		var deadline = Environment.TickCount64 + timeoutMilliseconds;
		while (!await condition())
		{
			if (Environment.TickCount64 > deadline)
				Assert.Fail($"Timed out waiting for {what}.");
			await Task.Delay(20);
		}
	}

	public static async Task EventuallyAsync(Func<bool> condition, string what, int timeoutMilliseconds = 15_000) =>
		await EventuallyAsync(() => Task.FromResult(condition()), what, timeoutMilliseconds);

	/// <summary>A unit vector in three dimensions whose cosine to (1, 0, 0) is <paramref name="cosine"/>.</summary>
	public static float[] Angle(double cosine) => [(float)cosine, (float)Math.Sqrt(1 - cosine * cosine), 0f];

	/// <summary>An embedder that gives each listed text its vector, and (0, 0, 1) to any other text.</summary>
	public static HashingEmbedder Mapped(IReadOnlyDictionary<string, float[]> vectors, double duplicate = 0.9, double minimum = 0.5) => new()
	{
		MinSimilarity = minimum,
		DuplicateSimilarity = duplicate,
		Override = (text, _) => vectors.TryGetValue(text, out var vector) ? vector : [0f, 0f, 1f],
	};

	public void Dispose()
	{
		if (_disposed)
			return;
		_disposed = true;
		try
		{
			Hub.Dispose();
		}
		finally
		{
			try
			{
				if (Directory.Exists(Folder))
					Directory.Delete(Folder, true);
			}
			catch (IOException)
			{
				// A background rebuild may still hold the file for a moment; a leftover temp folder does not fail a test.
			}
		}
	}
}
