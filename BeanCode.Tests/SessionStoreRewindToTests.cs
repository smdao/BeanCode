using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>A saved session can be taken back to just before any of its user messages, the way the last exchange can with <c>Rewind</c>.</summary>
public class SessionStoreRewindToTests : IDisposable
{
	readonly string _folder = SessionTestData.NewFolder();
	readonly SessionStore _store;

	public SessionStoreRewindToTests() => _store = new SessionStore(_folder);

	public void Dispose()
	{
		if (Directory.Exists(_folder))
			Directory.Delete(_folder, true);
	}

	string FileOf(string id) => Path.Combine(_folder, id + ".jsonl");

	[Fact]
	public void Rewinding_to_the_second_message_keeps_the_first_exchange_and_counts_what_was_taken_back()
	{
		SessionTestData.Exchanges(_store, "s", 3);

		var taken = _store.RewindTo("s", 1);

		Assert.Equal(2, taken);
		Assert.Equal(["question 0", "answer 0"], SessionTestData.Texts(_store.Load("s")!));
	}

	[Fact]
	public void Rewinding_to_the_first_message_empties_the_session_but_keeps_the_file()
	{
		SessionTestData.Exchanges(_store, "s", 3);
		var before = File.ReadAllLines(FileOf("s"));

		var taken = _store.RewindTo("s", 0);

		Assert.Equal(3, taken);
		Assert.Empty(_store.Load("s")!.Messages);
		Assert.Empty(_store.List());
		var after = File.ReadAllLines(FileOf("s"));
		Assert.Equal(before, after[..before.Length]);
		Assert.Equal(3, after.Length - before.Length);
		Assert.All(after[before.Length..], line => Assert.Contains("\"T\":\"rewind\"", line));
	}

	[Fact]
	public void Rewinding_to_the_last_message_takes_back_one_exchange_like_rewind()
	{
		SessionTestData.Exchanges(_store, "s", 3);

		Assert.Equal(1, _store.RewindTo("s", 2));

		Assert.Equal(["question 0", "answer 0", "question 1", "answer 1"], SessionTestData.Texts(_store.Load("s")!));
	}

	[Fact]
	public void A_second_rewind_after_new_messages_cuts_at_the_new_position()
	{
		SessionTestData.Exchanges(_store, "s", 3);
		_store.RewindTo("s", 1);
		_store.Append("s", [new SessionRecord("user", SessionTestData.Minute(20), Text: "new question"), new SessionRecord("assistant", SessionTestData.Minute(21), Text: "new answer")]);
		Assert.Equal(["question 0", "answer 0", "new question", "new answer"], SessionTestData.Texts(_store.Load("s")!));

		var taken = _store.RewindTo("s", 1);

		Assert.Equal(1, taken);
		Assert.Equal(["question 0", "answer 0"], SessionTestData.Texts(_store.Load("s")!));
	}

	[Theory]
	[InlineData(3)]
	[InlineData(4)]
	[InlineData(-1)]
	public void An_index_that_is_not_a_user_message_is_out_of_range_and_changes_nothing(int index)
	{
		SessionTestData.Exchanges(_store, "s", 3);
		var before = File.ReadAllLines(FileOf("s"));

		Assert.Throws<ArgumentOutOfRangeException>(() => _store.RewindTo("s", index));

		Assert.Equal(before, File.ReadAllLines(FileOf("s")));
	}

	[Fact]
	public void An_unknown_session_cannot_be_rewound()
	{
		Assert.Throws<InvalidOperationException>(() => _store.RewindTo("missing", 0));
		Assert.False(File.Exists(FileOf("missing")));
	}

	[Fact]
	public void A_compaction_summary_cannot_be_rewound_to_but_the_messages_after_it_can()
	{
		SessionTestData.Exchanges(_store, "s", 2);
		_store.Append("s", [new SessionRecord("compact", SessionTestData.Minute(10), Text: "We talked about two questions.")]);
		SessionTestData.Exchanges(_store, "s", 2, firstMinute: 20);
		// The replay is now: the summary and its acknowledgement, then two new exchanges (the helper numbers them from 0 again).
		var users = _store.Load("s")!.Messages.Where(m => m.Role == "user").ToList();
		Assert.True(SessionStore.IsSummary(users[0].Text));
		Assert.Equal(3, users.Count);
		var before = File.ReadAllLines(FileOf("s"));

		Assert.Throws<InvalidOperationException>(() => _store.RewindTo("s", 0));
		Assert.Equal(before, File.ReadAllLines(FileOf("s")));

		Assert.Equal(2, _store.RewindTo("s", 1));
		var kept = _store.Load("s")!.Messages;
		Assert.Equal(2, kept.Count);
		Assert.True(SessionStore.IsSummary(kept[0].Text));
		Assert.Equal("assistant", kept[1].Role);
	}

	[Fact]
	public void The_messages_of_a_loaded_session_carry_the_times_of_their_lines()
	{
		SessionTestData.Exchanges(_store, "s", 2);
		_store.Append("s", [new SessionRecord("compact", SessionTestData.Minute(30), Text: "Summary text.")]);
		SessionTestData.Exchanges(_store, "t", 2);

		var plain = _store.Load("t")!.Messages;
		Assert.Equal([SessionTestData.Minute(0), SessionTestData.Minute(1), SessionTestData.Minute(2), SessionTestData.Minute(3)], plain.Select(m => m.At));

		// A compaction replaces the messages by a summary pair, both stamped with the time of the compaction.
		var compacted = _store.Load("s")!.Messages;
		Assert.Equal(2, compacted.Count);
		Assert.All(compacted, m => Assert.Equal(SessionTestData.Minute(30), m.At));
	}

	[Fact]
	public async Task A_message_of_a_running_client_has_no_time_and_saving_a_loaded_session_keeps_the_times()
	{
		SessionTestData.Exchanges(_store, "s", 1);
		await using var client = new AgentClient(new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = Path.Combine(_folder, "data"), WorkspacePath = Path.Combine(_folder, "w"), SessionStore = _store, Resume = "s" });
		Assert.All(client.Transcript, m => Assert.Null(m.At));

		var loaded = _store.Load("s")!;
		_store.Save(loaded with { Id = "copy" });

		Assert.Equal(loaded.Messages.Select(m => m.At), _store.Load("copy")!.Messages.Select(m => m.At));
	}

	[Fact]
	public async Task A_client_resumed_after_the_cut_starts_from_the_kept_messages_and_appends_after_them()
	{
		SessionTestData.Exchanges(_store, "s", 3);
		_store.RewindTo("s", 1);
		var chat = new ScriptedModelChat(_ => [new TextContent("a fresh answer")]);
		await using var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = Path.Combine(_folder, "data"),
			WorkspacePath = Path.Combine(_folder, "w"),
			SessionStore = _store,
			Resume = "s",
		});

		await foreach (var _ in client.QueryAsync("a fresh question"))
		{
		}

		// The model saw the kept exchange and the new question only.
		var seen = chat.Calls[0].Where(m => m.Role == ChatRole.User || m.Role == ChatRole.Assistant).Select(m => m.Text).ToList();
		Assert.Contains("question 0", seen);
		Assert.Contains("answer 0", seen);
		Assert.DoesNotContain("question 1", seen);
		Assert.DoesNotContain("answer 2", seen);
		// The file replays as the kept exchange followed by the new one.
		Assert.Equal(["question 0", "answer 0", "a fresh question", "a fresh answer"], SessionTestData.Texts(_store.Load("s")!));
	}
}
