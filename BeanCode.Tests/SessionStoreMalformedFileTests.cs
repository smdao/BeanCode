using System.Text.Json;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A session file is read by hosts that did not write it (the Agent Swarm explorer, the command line) and by a client that was stopped in the middle of a write, so a file that is empty, has junk
/// in it or ends in half a line must never make the session, or the list that holds it, unreadable; and a session id, which a host passes on from a chat, never reaches a file outside the
/// session's folder.
/// </summary>
public class SessionStoreMalformedFileTests : IDisposable
{
	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-malformed-test-" + Guid.NewGuid().ToString("N"));
	readonly string _folder;
	readonly SessionStore _store;

	public SessionStoreMalformedFileTests()
	{
		_folder = Path.Combine(_root, "projects", "p");
		Directory.CreateDirectory(_folder);
		_store = new SessionStore(_folder);
	}

	public void Dispose() => Directory.Delete(_root, true);

	string FileOf(string id) => Path.Combine(_folder, id + ".jsonl");

	static string Line(string type, int minute, string? text = null) =>
		JsonSerializer.Serialize(new SessionRecord(type, SessionTestData.Minute(minute), Text: text), new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

	string WriteLines(string id, params string[] lines)
	{
		File.WriteAllLines(FileOf(id), lines);
		return FileOf(id);
	}

	// ---- files with nothing in them ----

	[Fact]
	public void An_empty_session_file_loads_as_a_session_with_no_messages_and_is_not_listed()
	{
		File.WriteAllBytes(FileOf("empty"), []);

		var session = _store.Load("empty");

		Assert.NotNull(session);
		Assert.Empty(session.Messages);
		Assert.Empty(_store.List());
		Assert.Empty(_store.List(includeArchived: true));
		Assert.Null(_store.Latest());
	}

	[Fact]
	public void A_file_of_blank_lines_and_a_meta_line_only_is_not_listed_either()
	{
		WriteLines("blank", "", "   ", Line("meta", 0, "blank"), "", "\t");

		Assert.Empty(Assert.IsAssignableFrom<AgentSession>(_store.Load("blank")).Messages);
		Assert.Empty(_store.List());
	}

	[Fact]
	public void An_empty_file_beside_a_good_session_does_not_hide_the_good_one()
	{
		SessionTestData.Exchanges(_store, "good", 1);
		File.WriteAllBytes(FileOf("empty"), []);

		Assert.Equal(["good"], _store.List().Select(s => s.Id));
		Assert.Equal("good", _store.Latest());
	}

	// ---- junk and half lines ----

	[Fact]
	public void A_half_written_last_line_keeps_every_line_before_it()
	{
		var path = WriteLines("half", Line("meta", 0, "half"), Line("user", 1, "question"), Line("assistant", 2, "answer"));
		File.AppendAllText(path, "{\"T\":\"user\",\"At\":\"2026-11-23T09:03");

		var session = Assert.IsAssignableFrom<AgentSession>(_store.Load("half"));

		Assert.Equal(["question", "answer"], SessionTestData.Texts(session));
		Assert.Equal(["half"], _store.List().Select(s => s.Id));
	}

	[Theory]
	[InlineData("null")]
	[InlineData("[]")]
	[InlineData("[1,2,3]")]
	[InlineData("42")]
	[InlineData("\"just text\"")]
	[InlineData("{")]
	[InlineData("}{")]
	[InlineData("{\"T\":5}")]
	[InlineData("{\"T\":\"user\",\"At\":\"not a date\"}")]
	[InlineData("{\"T\":\"user\",\"At\":\"2026-11-23T09:00:00+00:00\",\"Text\":5}")]
	[InlineData("{\"T\":\"assistant\",\"At\":\"2026-11-23T09:00:00+00:00\",\"Steps\":\"not a list\"}")]
	[InlineData("\u0001\u0002\u0003 not json at all")]
	public void A_line_that_is_not_a_record_is_skipped_wherever_it_stands(string junk)
	{
		WriteLines("junk", Line("meta", 0, "junk"), Line("user", 1, "before"), junk, Line("assistant", 2, "after"));

		var session = Assert.IsAssignableFrom<AgentSession>(_store.Load("junk"));

		Assert.Equal(["before", "after"], SessionTestData.Texts(session));
		Assert.Equal(["junk"], _store.List().Select(s => s.Id));
	}

	[Fact]
	public void A_record_with_no_time_no_type_or_a_type_nobody_knows_is_read_without_failing()
	{
		WriteLines(
			"odd",
			Line("meta", 0, "odd"),
			"{\"T\":\"user\",\"Text\":\"no time\"}",
			"{\"Text\":\"no type\"}",
			"{\"T\":\"hologram\",\"At\":\"2026-11-23T09:05:00+00:00\",\"Text\":\"a kind of line a later version may write\"}",
			"{\"T\":\"assistant\",\"At\":\"2026-11-23T09:06:00+00:00\",\"Text\":\"answer\",\"Extra\":{\"deep\":[1,2,3]}}");

		var session = Assert.IsAssignableFrom<AgentSession>(_store.Load("odd"));

		Assert.Equal(["no time", "answer"], SessionTestData.Texts(session));
		Assert.Single(_store.List());
	}

	[Fact]
	public void Random_bytes_in_the_middle_of_a_file_cost_only_the_lines_they_touch()
	{
		var path = FileOf("bytes");
		var noise = new byte[2000];
		new Random(7).NextBytes(noise);
		using (var stream = File.Create(path))
		{
			stream.Write(System.Text.Encoding.UTF8.GetBytes(Line("meta", 0, "bytes") + "\n" + Line("user", 1, "before") + "\n"));
			stream.Write(noise);
			stream.Write(System.Text.Encoding.UTF8.GetBytes("\n" + Line("assistant", 2, "after") + "\n"));
		}

		var session = Assert.IsAssignableFrom<AgentSession>(_store.Load("bytes"));

		Assert.Equal("before", session.Messages[0].Text);
		Assert.Equal("after", session.Messages[^1].Text);
		Assert.Single(_store.List());
	}

	[Fact]
	public void A_message_of_five_megabytes_is_read_and_the_preview_stays_short()
	{
		var big = new string('x', 5_000_000);
		WriteLines("big", Line("meta", 0, "big"), Line("user", 1, big), Line("assistant", 2, "ok"));

		var listed = Assert.Single(_store.List());

		Assert.Equal(2, listed.Messages);
		Assert.True(listed.Preview!.Length <= 140, listed.Preview.Length.ToString());
		Assert.Equal(5_000_000, _store.Load("big")!.Messages[0].Text.Length);
	}

	// ---- a one-object file of an older version ----

	[Theory]
	[InlineData("{}")]
	[InlineData("{\"Id\":\"old\"}")]
	[InlineData("{\"Id\":\"old\",\"Saved\":\"2026-11-23T09:00:00+00:00\",\"Messages\":null,\"Tasks\":null}")]
	[InlineData("{\"Id\":\"old\",\"Saved\":\"2026-11-23T09:00:00+00:00\",\"Messages\":[null],\"Tasks\":[]}")]
	[InlineData("{\"Id\":\"old\",\"Saved\":\"2026-11-23T09:00:00+00:00\",\"Messages\":[{\"Role\":\"user\",\"Text\":\"hi\"}]}")]
	[InlineData("[]")]
	[InlineData("null")]
	[InlineData("")]
	[InlineData("not json")]
	public void An_old_one_object_file_that_is_not_a_session_does_not_make_the_list_of_the_others_fail(string oldFile)
	{
		SessionTestData.Exchanges(_store, "good", 1);
		File.WriteAllText(Path.Combine(_folder, "old.json"), oldFile);

		var listed = _store.List();

		Assert.Contains("good", listed.Select(s => s.Id));
	}

	[Theory]
	[InlineData("{}")]
	[InlineData("{\"Id\":\"old\"}")]
	[InlineData("{\"Id\":\"old\",\"Saved\":\"2026-11-23T09:00:00+00:00\",\"Messages\":null,\"Tasks\":null}")]
	public void Loading_an_old_one_object_file_that_is_not_a_session_gives_no_session_and_does_not_throw(string oldFile)
	{
		File.WriteAllText(Path.Combine(_folder, "old.json"), oldFile);

		var session = _store.Load("old");

		Assert.True(session is null || session.Messages.Count == 0);
	}

	// ---- what the changing members do with such a file ----

	[Fact]
	public void Archive_rewind_and_unarchive_work_on_a_file_that_has_junk_lines_in_the_middle()
	{
		WriteLines("worn", Line("meta", 0, "worn"), Line("user", 1, "one"), "garbage", Line("assistant", 2, "re: one"), "{", Line("user", 3, "two"), Line("assistant", 4, "re: two"));

		_store.Archive("worn");
		Assert.Empty(_store.List());
		_store.Unarchive("worn");
		Assert.Single(_store.List());

		Assert.Equal(1, _store.RewindTo("worn", 1));
		Assert.Equal(["one", "re: one"], SessionTestData.Texts(_store.Load("worn")!));
	}

	// A client that was killed in the middle of a write leaves half a line at the end of its file, which a reader skips (above). What is appended after it, whoever appends it, must be a line of its own.

	string WriteWithHalfLastLine(string id)
	{
		var path = WriteLines(id, Line("meta", 0, id), Line("user", 1, "one"), Line("assistant", 2, "re: one"), Line("user", 3, "two"), Line("assistant", 4, "re: two"));
		File.AppendAllText(path, "{\"T\":\"assistant\",\"At\":\"2026-11-23T09:05");
		return path;
	}

	[Fact]
	public void A_record_appended_to_a_file_that_ends_in_half_a_line_is_read_back()
	{
		WriteWithHalfLastLine("torn");

		_store.Append("torn", [new SessionRecord("user", SessionTestData.Minute(10), Text: "three")]);

		Assert.Equal(["one", "re: one", "two", "re: two", "three"], SessionTestData.Texts(_store.Load("torn")!));
	}

	[Fact]
	public void Archiving_a_session_whose_file_ends_in_half_a_line_hides_it()
	{
		WriteWithHalfLastLine("torn");

		_store.Archive("torn");

		Assert.Empty(_store.List());
		Assert.True(Assert.Single(_store.List(includeArchived: true)).Archived);
	}

	[Fact]
	public void Rewinding_a_session_whose_file_ends_in_half_a_line_takes_the_messages_back()
	{
		WriteWithHalfLastLine("torn");

		var taken = _store.RewindTo("torn", 1);

		Assert.Equal(1, taken);
		Assert.Equal(["one", "re: one"], SessionTestData.Texts(_store.Load("torn")!));
	}

	[Fact]
	public void Archiving_an_empty_file_is_harmless_and_the_session_stays_unlisted()
	{
		File.WriteAllBytes(FileOf("empty"), []);

		_store.Archive("empty");

		Assert.Empty(_store.List(includeArchived: true));
		Assert.NotNull(_store.Load("empty"));
	}

	[Fact]
	public void A_rewind_of_a_file_with_no_message_is_out_of_range_and_changes_nothing()
	{
		File.WriteAllBytes(FileOf("empty"), []);

		Assert.Throws<ArgumentOutOfRangeException>(() => _store.RewindTo("empty", 0));
		Assert.Empty(File.ReadAllBytes(FileOf("empty")));
	}

	// ---- a session id can name no file outside the folder ----

	[Theory]
	[InlineData("../outside")]
	[InlineData("..\\outside")]
	[InlineData("sub/../../outside")]
	[InlineData("../../outside")]
	[InlineData("/outside")]
	[InlineData("....//outside")]
	public void A_session_id_with_separators_never_reaches_a_file_outside_the_folder(string id)
	{
		var outside = Path.Combine(_root, "projects", "outside.jsonl");
		var above = Path.Combine(_root, "outside.jsonl");
		File.WriteAllText(outside, "keep");
		File.WriteAllText(above, "keep");
		var before = Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().ToArray();

		Assert.Null(_store.Load(id));
		Assert.Throws<InvalidOperationException>(() => _store.Archive(id));
		Assert.Throws<InvalidOperationException>(() => _store.RewindTo(id, 0));
		Assert.False(_store.Delete(id));

		Assert.Equal("keep", File.ReadAllText(outside));
		Assert.Equal("keep", File.ReadAllText(above));
		Assert.Equal(before, Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().ToArray());
	}

	[Theory]
	[InlineData("../outside")]
	[InlineData("..\\outside")]
	[InlineData("sub/../../outside")]
	[InlineData("/outside")]
	public void Writing_a_session_under_an_id_with_separators_writes_inside_the_folder_only(string id)
	{
		var outside = Path.Combine(_root, "projects", "outside.jsonl");
		File.WriteAllText(outside, "keep");

		_store.Append(id, [new SessionRecord("user", SessionTestData.Minute(1), Text: "hello")]);
		_store.Save(new AgentSession(id + "2", SessionTestData.Minute(2), [new TranscriptMessage("user", "hi")], []));

		Assert.Equal("keep", File.ReadAllText(outside));
		Assert.All(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Where(f => f != outside), file => Assert.Equal(_folder, Path.GetDirectoryName(file)));
	}

	// ---- two writers on one session ----

	[Fact]
	public void Two_stores_on_one_folder_appending_at_once_lose_no_line()
	{
		// The app keeps a client's store open while a rename or an archive from the explorer appends through a store of its own over the same file: each store has its own lock.
		const int batches = 600;
		var other = new SessionStore(_folder);
		SessionTestData.Exchanges(_store, "shared", 1);
		using var start = new Barrier(2);

		Thread Writer(SessionStore store, string who) => new(() =>
		{
			start.SignalAndWait();
			for (var batch = 0; batch < batches; batch++)
				store.Append("shared", [new SessionRecord("user", SessionTestData.Minute(10 + batch), Text: $"{who} {batch}"), new SessionRecord("assistant", SessionTestData.Minute(10 + batch), Text: $"re {who} {batch}")]);
		});

		var writers = new[] { Writer(_store, "a"), Writer(other, "b") };
		foreach (var writer in writers)
			writer.Start();
		foreach (var writer in writers)
			writer.Join();

		var lines = File.ReadAllLines(FileOf("shared")).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
		Assert.Equal(1 + 2 + 2 * 2 * batches, lines.Length);
		Assert.All(lines, line => Assert.NotNull(JsonSerializer.Deserialize<SessionRecord>(line)));
		Assert.Equal(2 + 2 * 2 * batches, _store.Load("shared")!.Messages.Count);
	}
}
