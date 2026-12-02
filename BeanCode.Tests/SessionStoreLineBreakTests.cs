using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A program that was stopped in the middle of a write leaves a session file without a line break at its end. The first fix round makes <see cref="SessionStore.Append"/> end that line first. These tests
/// look at what is left to go wrong: every kind of ending, a last record that is whole but not ended, a half character, two writers at once, and the members that append (<c>Archive</c>,
/// <c>Unarchive</c>, <c>RewindTo</c>) after each other over such a file.
/// </summary>
public class SessionStoreLineBreakTests : IDisposable
{
	static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

	readonly string _folder = SessionTestData.NewFolder();
	readonly SessionStore _store;

	public SessionStoreLineBreakTests()
	{
		Directory.CreateDirectory(_folder);
		_store = new SessionStore(_folder);
	}

	public void Dispose() => Directory.Delete(_folder, true);

	string FileOf(string id) => Path.Combine(_folder, id + ".jsonl");

	static string Line(string type, int minute, string? text = null) => JsonSerializer.Serialize(new SessionRecord(type, SessionTestData.Minute(minute), Text: text), Json);

	/// <summary>The three lines every file below starts with: a meta line, a question and its answer.</summary>
	static string[] ThreeLines => [Line("meta", 0, "tail"), Line("user", 1, "one"), Line("assistant", 2, "re: one")];

	/// <summary>Writes the three lines joined with a line feed, then <paramref name="tail"/> exactly as given.</summary>
	string WriteWithTail(string id, string tail)
	{
		var text = string.Join('\n', ThreeLines) + tail;
		File.WriteAllText(FileOf(id), text);
		return text;
	}

	string[] ReadTexts(string id) => SessionTestData.Texts(_store.Load(id)!);

	// ---- every kind of ending ----

	[Theory]
	[InlineData("\n", false)]
	[InlineData("\r\n", false)]
	[InlineData("\n\n", false)]
	[InlineData("", true)]
	[InlineData("\r", true)]
	[InlineData("\n{", true)]
	[InlineData("\n{\"T\":\"user\",\"At\":\"2026-11-23T09:03", true)]
	[InlineData("\n   ", true)]
	[InlineData("\n\t", true)]
	[InlineData("\n}", true)]
	[InlineData("\n]", true)]
	[InlineData("\nnot json at all", true)]
	public void A_record_appended_after_any_ending_of_the_file_is_a_line_of_its_own_and_what_was_there_is_kept_byte_for_byte(string tail, bool needsLineBreak)
	{
		var before = WriteWithTail("ending", tail);

		_store.Append("ending", [new SessionRecord("user", SessionTestData.Minute(10), Text: "two")]);

		var after = File.ReadAllText(FileOf("ending"));
		Assert.StartsWith(before, after, StringComparison.Ordinal);
		var added = after[before.Length..];
		var record = File.ReadAllLines(FileOf("ending")).Last();
		Assert.Equal((needsLineBreak ? Environment.NewLine : string.Empty) + record + Environment.NewLine, added);
		Assert.Equal(["one", "re: one", "two"], ReadTexts("ending"));
		Assert.EndsWith("\n", after, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("")]
	[InlineData("\n")]
	[InlineData("\r\n")]
	[InlineData("x")]
	[InlineData("{")]
	[InlineData(" ")]
	[InlineData("\0")]
	[InlineData("\uFEFF")]
	public void A_file_that_holds_next_to_nothing_takes_a_record_as_a_line_of_its_own(string content)
	{
		File.WriteAllText(FileOf("tiny"), content);

		_store.Append("tiny", [new SessionRecord("user", SessionTestData.Minute(10), Text: "two")]);

		Assert.Equal(["two"], ReadTexts("tiny"));
		Assert.EndsWith("\n", File.ReadAllText(FileOf("tiny")), StringComparison.Ordinal);
	}

	[Fact]
	public void A_file_of_a_single_meta_line_with_no_line_break_keeps_it_and_takes_the_record_after_it()
	{
		File.WriteAllText(FileOf("meta"), Line("meta", 0, "meta"));

		_store.Append("meta", [new SessionRecord("user", SessionTestData.Minute(10), Text: "two")]);

		Assert.Equal(["two"], ReadTexts("meta"));
		Assert.All(File.ReadAllLines(FileOf("meta")), line => Assert.True(IsRecord(line), line));
	}

	[Fact]
	public void A_last_record_that_is_whole_but_not_ended_is_kept_and_so_is_the_record_appended_after_it()
	{
		// The assistant's line is complete JSON and only its line break is missing: nothing may be taken for half a line.
		WriteWithTail("whole", string.Empty);

		_store.Append("whole", [new SessionRecord("user", SessionTestData.Minute(10), Text: "two")]);

		Assert.Equal(["one", "re: one", "two"], ReadTexts("whole"));
		var lines = File.ReadAllLines(FileOf("whole"));
		Assert.Equal(4, lines.Length);
		Assert.All(lines, line => Assert.True(IsRecord(line), line));
	}

	[Fact]
	public void A_file_that_ends_in_half_of_a_character_that_takes_three_bytes_is_ended_before_the_next_record()
	{
		var bytes = new List<byte>(Encoding.UTF8.GetBytes(string.Join('\n', ThreeLines) + "\n{\"T\":\"user\",\"At\":\"2026-11-23T09:03:00+00:00\",\"Text\":\""));
		bytes.AddRange(Encoding.UTF8.GetBytes("€").Take(2));
		File.WriteAllBytes(FileOf("euro"), [.. bytes]);

		_store.Append("euro", [new SessionRecord("user", SessionTestData.Minute(10), Text: "price €5")]);

		Assert.Equal(["one", "re: one", "price €5"], ReadTexts("euro"));
	}

	[Fact]
	public void Appending_to_a_clean_file_over_and_over_adds_no_blank_line()
	{
		WriteWithTail("clean", "\n");

		for (var n = 0; n < 50; n++)
			_store.Append("clean", [new SessionRecord("user", SessionTestData.Minute(10 + n), Text: $"more {n}")]);

		var lines = File.ReadAllLines(FileOf("clean"));
		Assert.Equal(3 + 50, lines.Length);
		Assert.All(lines, line => Assert.False(string.IsNullOrWhiteSpace(line)));
	}

	[Fact]
	public void The_half_line_is_ended_once_and_a_second_append_does_not_end_it_again()
	{
		WriteWithTail("once", "\n{\"T\":\"user\",\"At\":\"2026-11-23T09:03");

		_store.Append("once", [new SessionRecord("user", SessionTestData.Minute(10), Text: "two")]);
		_store.Append("once", [new SessionRecord("assistant", SessionTestData.Minute(11), Text: "re: two")]);

		var lines = File.ReadAllLines(FileOf("once"));
		Assert.Equal(3 + 1 + 2, lines.Length);
		Assert.Single(lines, line => !IsRecord(line));
	}

	static bool IsRecord(string line)
	{
		try
		{
			return JsonSerializer.Deserialize<SessionRecord>(line, Json) is not null;
		}
		catch (JsonException)
		{
			return false;
		}
	}

	// ---- two writers on a file with half a last line ----

	[Fact]
	public void Two_stores_appending_at_once_to_a_file_with_half_a_last_line_lose_only_the_half_line()
	{
		const int batches = 200;
		WriteWithTail("race", "\n{\"T\":\"assistant\",\"At\":\"2026-11-23T09:03:00+00:00\",\"Text\":\"cut off in the mid");
		using var start = new Barrier(2);
		var errors = new ConcurrentQueue<Exception>();

		Thread Writer(string who) => new(() =>
		{
			start.SignalAndWait();
			try
			{
				var store = new SessionStore(_folder);
				for (var batch = 0; batch < batches; batch++)
					store.Append("race", [new SessionRecord("user", SessionTestData.Minute(10 + batch), Text: $"{who} {batch}")]);
			}
			catch (Exception ex)
			{
				errors.Enqueue(ex);
			}
		})
		{ IsBackground = true };

		var writers = new[] { Writer("a"), Writer("b") };
		foreach (var writer in writers)
			writer.Start();
		foreach (var writer in writers)
			Assert.True(writer.Join(TimeSpan.FromSeconds(60)));

		Assert.Empty(errors);
		var texts = ReadTexts("race");
		Assert.Equal(2 + 2 * batches, texts.Length);
		Assert.Equal(2 * batches, texts.Skip(2).Distinct().Count());
		var lines = File.ReadAllLines(FileOf("race"));
		Assert.Single(lines, line => !IsRecord(line));
		Assert.EndsWith("\n", File.ReadAllText(FileOf("race")), StringComparison.Ordinal);
	}

	// ---- Archive, Unarchive and RewindTo after each other over such a file ----

	string WriteTwoExchangesAndHalfALine(string id)
	{
		File.WriteAllLines(FileOf(id), [Line("meta", 0, id), Line("user", 1, "one"), Line("assistant", 2, "re: one"), Line("user", 3, "two"), Line("assistant", 4, "re: two")]);
		File.AppendAllText(FileOf(id), "{\"T\":\"assistant\",\"At\":\"2026-11-23T09:05");
		return FileOf(id);
	}

	[Fact]
	public void Archive_unarchive_rewind_and_archive_again_over_a_file_that_ends_in_half_a_line_keep_one_clean_file()
	{
		var path = WriteTwoExchangesAndHalfALine("worn");

		_store.Archive("worn");
		Assert.Empty(_store.List());
		var archived = Assert.Single(_store.List(includeArchived: true));
		Assert.True(archived.Archived);
		Assert.Equal(SessionTestData.Minute(4), archived.Saved);

		_store.Unarchive("worn");
		Assert.False(Assert.Single(_store.List()).Archived);

		Assert.Equal(1, _store.RewindTo("worn", 1));
		Assert.Equal(["one", "re: one"], ReadTexts("worn"));

		_store.Archive("worn");
		var again = Assert.Single(_store.List(includeArchived: true));
		Assert.True(again.Archived);
		Assert.Equal(2, again.Messages);

		_store.Unarchive("worn");
		_store.Append("worn", [new SessionRecord("user", SessionTestData.Minute(20), Text: "three")]);
		Assert.Equal(["one", "re: one", "three"], ReadTexts("worn"));
		Assert.Single(File.ReadAllLines(path), line => !IsRecord(line));
		Assert.EndsWith("\n", File.ReadAllText(path), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("{\"T\":\"rewind\",\"At\":\"2026-11-23T09:09")]
	[InlineData("{\"T\":\"archived\",\"At\":\"2026-11-23T09:09:00+00:00\",\"Ok\":tr")]
	[InlineData("{\"T\":\"title\",\"At\":\"2026-11-23T09:09:00+00:00\",\"Text\":\"Half a ti")]
	public void A_half_written_rewind_archive_or_title_line_changes_nothing_and_the_next_one_of_each_works(string half)
	{
		File.WriteAllLines(FileOf("torn"), [Line("meta", 0, "torn"), Line("user", 1, "one"), Line("assistant", 2, "re: one"), Line("user", 3, "two"), Line("assistant", 4, "re: two")]);
		File.AppendAllText(FileOf("torn"), half);

		Assert.Equal(["one", "re: one", "two", "re: two"], ReadTexts("torn"));
		Assert.False(Assert.Single(_store.List()).Archived);
		Assert.Null(_store.Load("torn")!.Title);

		Assert.Equal(1, _store.RewindTo("torn", 1));
		_store.Archive("torn");
		_store.Append("torn", [new SessionRecord("title", SessionTestData.Minute(30), Text: "Whole title")]);

		Assert.Equal(["one", "re: one"], ReadTexts("torn"));
		Assert.True(Assert.Single(_store.List(includeArchived: true)).Archived);
		Assert.Equal("Whole title", _store.Load("torn")!.Title);
	}

	[Fact]
	public void Rewinding_to_the_first_message_of_a_file_with_half_a_line_empties_the_session_and_it_leaves_the_list()
	{
		WriteTwoExchangesAndHalfALine("empty");

		Assert.Equal(2, _store.RewindTo("empty", 0));

		Assert.Empty(ReadTexts("empty"));
		Assert.Empty(_store.List());
		Assert.Null(_store.Latest());
	}
}
