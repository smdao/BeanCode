using System.Text.Json;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>A saved session can be hidden from the lists and shown again; its file keeps every line and it still resumes by id.</summary>
public class SessionStoreArchiveTests : IDisposable
{
	readonly string _folder = SessionTestData.NewFolder();
	readonly SessionStore _store;

	public SessionStoreArchiveTests() => _store = new SessionStore(_folder);

	public void Dispose()
	{
		if (Directory.Exists(_folder))
			Directory.Delete(_folder, true);
	}

	string FileOf(string id) => Path.Combine(_folder, id + ".jsonl");

	[Fact]
	public void Archiving_hides_the_session_from_the_list_and_from_latest()
	{
		SessionTestData.Exchanges(_store, "one", 1);
		SessionTestData.Exchanges(_store, "two", 1, firstMinute: 10);
		Assert.Equal(["two", "one"], _store.List().Select(s => s.Id));

		_store.Archive("two");

		Assert.Equal(["one"], _store.List().Select(s => s.Id));
		Assert.Equal("one", _store.Latest());
	}

	[Fact]
	public void The_list_can_include_archived_sessions_and_marks_them()
	{
		SessionTestData.Exchanges(_store, "one", 1);
		SessionTestData.Exchanges(_store, "two", 1, firstMinute: 10);
		_store.Archive("two");

		var all = _store.List(includeArchived: true);

		Assert.Equal(["two", "one"], all.Select(s => s.Id));
		Assert.True(all[0].Archived);
		Assert.False(all[1].Archived);
		Assert.All(_store.List(), s => Assert.False(s.Archived));
	}

	[Fact]
	public void Unarchiving_shows_the_session_again()
	{
		SessionTestData.Exchanges(_store, "one", 1);
		_store.Archive("one");

		_store.Unarchive("one");

		var listed = Assert.Single(_store.List());
		Assert.Equal("one", listed.Id);
		Assert.False(listed.Archived);
	}

	[Fact]
	public void The_last_archived_line_wins()
	{
		SessionTestData.Exchanges(_store, "one", 1);

		_store.Archive("one");
		_store.Unarchive("one");
		_store.Archive("one");
		Assert.Empty(_store.List());

		_store.Archive("one");
		_store.Unarchive("one");
		Assert.Single(_store.List());
	}

	[Fact]
	public void An_archived_session_still_loads_with_its_messages_and_keeps_its_time()
	{
		SessionTestData.Exchanges(_store, "one", 2);
		var before = _store.Load("one")!;

		_store.Archive("one");
		var after = _store.Load("one")!;

		Assert.Equal(["question 0", "answer 0", "question 1", "answer 1"], SessionTestData.Texts(after));
		// Hiding a session is no activity in it: it does not move up the list when it is shown again.
		Assert.Equal(before.Saved, after.Saved);
		_store.Unarchive("one");
		Assert.Equal(before.Saved, _store.List().Single().Saved);
	}

	[Fact]
	public void The_file_only_grows_and_the_flag_is_the_ok_field_of_an_archived_line()
	{
		SessionTestData.Exchanges(_store, "one", 1);
		var before = File.ReadAllLines(FileOf("one"));

		_store.Archive("one");
		_store.Unarchive("one");

		var after = File.ReadAllLines(FileOf("one"));
		Assert.Equal(before.Length + 2, after.Length);
		Assert.Equal(before, after[..before.Length]);
		using var archived = JsonDocument.Parse(after[^2]);
		Assert.Equal("archived", archived.RootElement.GetProperty("T").GetString());
		Assert.True(archived.RootElement.GetProperty("Ok").GetBoolean());
		using var shown = JsonDocument.Parse(after[^1]);
		Assert.False(shown.RootElement.GetProperty("Ok").GetBoolean());
	}

	[Fact]
	public void An_unknown_session_cannot_be_archived_or_unarchived_and_no_file_is_made()
	{
		Assert.Throws<InvalidOperationException>(() => _store.Archive("missing"));
		Assert.Throws<InvalidOperationException>(() => _store.Unarchive("missing"));
		Assert.False(File.Exists(FileOf("missing")));
	}

	[Fact]
	public async Task A_client_resumes_an_archived_session_by_its_id()
	{
		SessionTestData.Exchanges(_store, "one", 1);
		_store.Archive("one");

		using var chat = new NoModelChat();
		await using var client = new AgentClient(new AgentClientOptions { ChatClient = chat, DataPath = Path.Combine(_folder, "data"), WorkspacePath = Path.Combine(_folder, "w"), SessionStore = _store, Resume = "one" });

		Assert.Equal("one", client.SessionId);
		Assert.Equal(["question 0", "answer 0"], client.Transcript.Select(m => m.Text));
		Assert.Empty(client.ListSessions());
	}

	[Fact]
	public void An_old_one_object_session_is_archived_after_it_is_converted()
	{
		Directory.CreateDirectory(_folder);
		var old = new AgentSession("old", SessionTestData.Minute(0), [new("user", "hello"), new("assistant", "hi")], []);
		File.WriteAllText(Path.Combine(_folder, "old.json"), JsonSerializer.Serialize(old));
		Assert.Single(_store.List());

		_store.Archive("old");

		Assert.Empty(_store.List());
		Assert.Equal("old", Assert.Single(_store.List(includeArchived: true)).Id);
		Assert.Equal(["hello", "hi"], SessionTestData.Texts(_store.Load("old")!));
	}
}
