using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The first fix round made the lock of <see cref="SessionStore"/> one for the whole process, so two stores over one file lose no line. A lock that wide must not make unrelated files wait on each
/// other for ever, must not be held while a caller's code runs or across an await, and must not break <see cref="SessionStore.Save"/>, which two stores can now call for one id at once.
/// </summary>
public class SessionStoreSharedGateTests : IDisposable
{
	static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-gate-test-" + Guid.NewGuid().ToString("N"));

	public void Dispose()
	{
		if (Directory.Exists(_root))
			Directory.Delete(_root, true);
	}

	string FolderOf(string name) => Path.Combine(_root, "projects", name);

	static SessionRecord Message(string role, int minute, string text) => new(role, SessionTestData.Minute(minute), Text: text);

	/// <summary>Runs the work on threads of their own, released together, and fails when one throws or does not end: a deadlock shows as a test that fails, not as one that never returns.</summary>
	static void RunTogether(IReadOnlyList<Action> work)
	{
		using var start = new Barrier(work.Count);
		var errors = new ConcurrentQueue<Exception>();
		var threads = work.Select(action => new Thread(() =>
		{
			start.SignalAndWait();
			try
			{
				action();
			}
			catch (Exception ex)
			{
				errors.Enqueue(ex);
			}
		})
		{ IsBackground = true }).ToList();
		foreach (var thread in threads)
			thread.Start();
		foreach (var thread in threads)
			Assert.True(thread.Join(Patience), "a writer did not end in time: the gate may be deadlocked");
		Assert.Empty(errors);
	}

	static void AppendMany(SessionStore store, string id, string who, int batches)
	{
		for (var batch = 0; batch < batches; batch++)
			store.Append(id, [Message("user", batch, $"{who} {batch}"), Message("assistant", batch, $"re {who} {batch}")]);
	}

	// ---- many stores, many files ----

	[Fact]
	public void Stores_on_many_files_in_many_folders_appending_at_once_each_keep_every_line()
	{
		const int files = 8;
		const int batches = 150;
		var work = new List<Action>();
		for (var i = 0; i < files; i++)
		{
			var folder = FolderOf("p" + i);
			var who = "w" + i;
			var id = "s" + i;
			work.Add(() => AppendMany(new SessionStore(folder), id, who, batches));
			if (i < 4)
			{
				// A second store over the same file, as the explorer's rename makes beside a running client.
				var other = "x" + i;
				work.Add(() => AppendMany(new SessionStore(folder), id, other, batches));
			}
		}

		RunTogether(work);

		for (var i = 0; i < files; i++)
		{
			var store = new SessionStore(FolderOf("p" + i));
			var expectedMessages = 2 * batches * (i < 4 ? 2 : 1);
			var session = Assert.IsAssignableFrom<AgentSession>(store.Load("s" + i));
			Assert.Equal(expectedMessages, session.Messages.Count);
			Assert.Equal(1 + expectedMessages, File.ReadAllLines(Path.Combine(store.Folder, $"s{i}.jsonl")).Length);
			Assert.Equal(expectedMessages, session.Messages.Select(m => m.Text).Distinct().Count());
		}
	}

	[Fact]
	public async Task Appends_from_many_pool_tasks_each_through_a_store_of_its_own_all_land_and_none_waits_for_ever()
	{
		const int tasks = 64;
		const int each = 20;
		var folder = FolderOf("shared");

		var runs = Enumerable.Range(0, tasks).Select(t => Task.Run(() =>
		{
			for (var n = 0; n < each; n++)
				new SessionStore(folder).Append("shared", [Message("user", n, $"task {t} message {n}")]);
		}));
		await Task.WhenAll(runs).WaitAsync(Patience);

		var texts = new SessionStore(folder).Load("shared")!.Messages.Select(m => m.Text).ToList();
		Assert.Equal(tasks * each, texts.Count);
		Assert.Equal(tasks * each, texts.Distinct().Count());
	}

	[Fact]
	public void Two_stores_saving_one_session_at_once_never_fail_and_leave_one_whole_session()
	{
		// Save writes a temporary file and moves it over the session's file: with a lock for each store two of them would write the same temporary file.
		const int saves = 300;
		var folder = FolderOf("saved");

		Action Saver(string who) => () =>
		{
			var store = new SessionStore(folder);
			for (var n = 0; n < saves; n++)
				store.Save(new AgentSession("one", SessionTestData.Minute(n), [new TranscriptMessage("user", $"{who} question {n}"), new TranscriptMessage("assistant", $"{who} answer {n}")], [], $"{who} title"));
		};

		RunTogether([Saver("a"), Saver("b")]);

		var path = Path.Combine(folder, "one.jsonl");
		Assert.All(File.ReadAllLines(path), line => Assert.NotNull(JsonSerializer.Deserialize<SessionRecord>(line)));
		Assert.False(File.Exists(path + ".tmp"));
		var session = Assert.IsAssignableFrom<AgentSession>(new SessionStore(folder).Load("one"));
		Assert.Equal(2, session.Messages.Count);
		Assert.Single(session.Messages.Select(m => m.Text[..1]).Distinct());
	}

	[Fact]
	public void A_reader_that_lists_and_loads_while_a_store_appends_never_fails_and_never_sees_fewer_messages()
	{
		// Windows does not let a file be appended to while another stream reads it, so this overlap is looked at on the systems that do.
		if (OperatingSystem.IsWindows())
			return;

		const int exchanges = 250;
		var folder = FolderOf("live");
		var store = new SessionStore(folder);
		SessionTestData.Exchanges(store, "live", 1);
		var writing = true;
		var writer = new Thread(() =>
		{
			for (var n = 1; n <= exchanges; n++)
				store.Append("live", [Message("user", 2 * n, $"question {n}"), Message("assistant", 2 * n + 1, $"answer {n}")]);
			Volatile.Write(ref writing, false);
		})
		{ IsBackground = true };
		var reader = new SessionStore(folder);
		var listedBefore = 0;
		var loadedBefore = 0;

		writer.Start();
		while (Volatile.Read(ref writing))
		{
			var listed = Assert.Single(reader.List()).Messages;
			var loaded = reader.Load("live")!.Messages.Count;
			Assert.True(listed >= listedBefore, $"the list showed {listed} messages after it had shown {listedBefore}");
			Assert.True(loaded >= loadedBefore, $"the session loaded with {loaded} messages after it had loaded with {loadedBefore}");
			(listedBefore, loadedBefore) = (listed, loaded);
		}

		Assert.True(writer.Join(Patience));
		Assert.Equal(2 * (exchanges + 1), reader.Load("live")!.Messages.Count);
	}

	// ---- what the lock may never be held across ----

	[Fact]
	public void The_gate_is_not_held_while_the_caller_enumerates_the_records_it_appends()
	{
		// An enumeration that waits for another thread to append to another session would deadlock if the lock were already taken when it runs.
		var folder = FolderOf("p");
		var store = new SessionStore(folder);
		var other = new SessionStore(FolderOf("q"));

		IEnumerable<SessionRecord> Records()
		{
			yield return Message("user", 0, "first");
			var elsewhere = Task.Run(() => other.Append("second", [Message("user", 1, "from another thread")]));
			Assert.True(elsewhere.Wait(TimeSpan.FromSeconds(20)), "an append from another thread waited for the append that was enumerating: the gate was held during the enumeration");
			yield return Message("assistant", 2, "last");
		}

		store.Append("first", Records());

		Assert.Equal(["first", "last"], store.Load("first")!.Messages.Select(m => m.Text));
		Assert.Equal(["from another thread"], other.Load("second")!.Messages.Select(m => m.Text));
	}

	[Fact]
	public void A_record_list_that_appends_to_another_session_of_the_same_store_while_it_is_enumerated_loses_neither()
	{
		var store = new SessionStore(FolderOf("p"));

		IEnumerable<SessionRecord> Records()
		{
			yield return Message("user", 0, "outer one");
			store.Append("inner", [Message("user", 1, "inner")]);
			yield return Message("assistant", 2, "outer two");
		}

		store.Append("outer", Records());

		Assert.Equal(["outer one", "outer two"], store.Load("outer")!.Messages.Select(m => m.Text));
		Assert.Equal(["inner"], store.Load("inner")!.Messages.Select(m => m.Text));
	}

	[Fact]
	public void No_member_of_the_store_is_asynchronous_so_the_gate_can_never_be_held_across_an_await()
	{
		const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		var asynchronous = typeof(SessionStore).GetMethods(all)
			.Where(method => method.GetCustomAttribute<AsyncStateMachineAttribute>() is not null || typeof(Task).IsAssignableFrom(method.ReturnType) || method.ReturnType.Name.StartsWith("ValueTask", StringComparison.Ordinal))
			.Select(method => method.Name)
			.ToList();

		Assert.Empty(asynchronous);
	}
}
