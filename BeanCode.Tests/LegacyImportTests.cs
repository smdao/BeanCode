using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The move of the old text file <c>memory.md</c> into the database. The file is deleted for good, so most cases are about the order of the
/// steps: stored, committed, checked, and only then deleted; and about a repeated import adding nothing.
/// </summary>
public class LegacyImportTests
{
	static readonly string[] Texts =
	[
		"I live in Da Lat",
		"My cat is called Mimi",
		"I like green tea",
		"Tôi thích cà phê sữa đá",
		"My sister lives in Hanoi",
		"I work as an engineer",
		"The wifi password is on the fridge",
		"I am allergic to peanuts",
		"My birthday is in March",
		"I walk to work every morning",
	];

	/// <summary>The local time of note <paramref name="index"/>: July, far from any change of the clock.</summary>
	static DateTime LocalTime(int index) => new DateTime(2025, 7, 1 + index, 9, 5 + index * 3, 0, DateTimeKind.Unspecified);

	static DateTimeOffset UtcOf(int index) => new(LocalTime(index), TimeZoneInfo.Local.GetUtcOffset(LocalTime(index)));

	static string LineOf(int index) => $"- {LocalTime(index).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} · {Texts[index]}";

	static string[] AllLines() => [.. Enumerable.Range(0, Texts.Length).Select(LineOf)];

	static string LegacyPath(MemoryRig rig) => Path.Combine(rig.Folder, "memory.md");

	static void WriteLegacy(MemoryRig rig, IEnumerable<string> lines, string newline = "\n", Encoding? encoding = null)
	{
		Directory.CreateDirectory(rig.Folder);
		File.WriteAllText(LegacyPath(rig), string.Join(newline, lines) + newline, encoding ?? new UTF8Encoding(false));
	}

	// ---- the good file ----

	[Fact]
	public async Task A_file_of_ten_lines_gives_ten_notes_with_their_original_times_and_the_file_is_deleted()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		// Lines that are not notes (a heading, blank lines, text without the dash and a space) are ignored, as the old store ignored them.
		string[] lines = ["# My notes", "", .. AllLines()[..5], "just some text", "-no space after the dash", .. AllLines()[5..], ""];
		WriteLegacy(rig, lines);

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Null(imported.Problem);
		Assert.Equal(10, imported.Imported);
		var listed = await rig.SendAsync(new ListMemories());
		Assert.Equal(Texts, listed.Hits.Select(h => h.Text));
		Assert.Equal(Enumerable.Range(0, 10).Select(UtcOf), listed.Hits.Select(h => h.CreatedAt));
		Assert.Equal(AllLines(), listed.Hits.Select(h => h.Line));
		Assert.False(File.Exists(LegacyPath(rig)));
		Assert.Equal(10, Assert.Single(rig.Events.OfType<LegacyNotesImported>()).Count);
		Assert.DoesNotContain(rig.Events, e => e is LegacyImportFailed);
	}

	[Fact]
	public async Task Windows_line_endings_and_a_byte_order_mark_do_not_matter()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, AllLines(), "\r\n", new UTF8Encoding(true));

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Equal(10, imported.Imported);
		Assert.Equal(Texts, await rig.TextsAsync());
		Assert.False(File.Exists(LegacyPath(rig)));
	}

	[Fact]
	public async Task A_file_that_is_not_there_imports_nothing_and_says_nothing()
	{
		using var rig = new MemoryRig(withEmbedder: false);

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Null(imported.Problem);
		Assert.Equal(0, imported.Imported);
		Assert.Empty(rig.Events);
	}

	[Fact]
	public async Task Old_notes_go_before_the_notes_saved_since_because_their_times_are_kept()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync("a note saved yesterday", "a note saved today");
		WriteLegacy(rig, AllLines());

		await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		var listed = await rig.SendAsync(new ListMemories());
		Assert.Equal([.. Texts, "a note saved yesterday", "a note saved today"], listed.Hits.Select(h => h.Text));
		Assert.Equal(Enumerable.Range(1, 12), listed.Hits.Select(h => h.Number));
	}

	// ---- a line that cannot be read ----

	[Fact]
	public async Task One_unreadable_line_stores_the_other_nine_publishes_a_failure_and_keeps_the_file_then_a_fixed_line_completes_it()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		var lines = AllLines();
		lines[4] = "- 2025-07-05 09:20 · "; // a date and no text: the one kind of "- " line that is not a note
		WriteLegacy(rig, lines);

		var first = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Null(first.Problem);
		Assert.Equal(9, first.Imported);
		Assert.Equal(Texts.Where((_, i) => i != 4), await rig.TextsAsync());
		Assert.True(File.Exists(LegacyPath(rig)));
		var failure = Assert.Single(rig.Events.OfType<LegacyImportFailed>());
		Assert.Contains("5", failure.Reason); // the line number in the file
		Assert.DoesNotContain(rig.Events, e => e is LegacyNotesImported);

		// The line is repaired; the second run adds the one note that is missing, creates no duplicate and deletes the file.
		lines[4] = LineOf(4);
		WriteLegacy(rig, lines);
		var second = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Null(second.Problem);
		Assert.Equal(1, second.Imported);
		var listed = await rig.TextsAsync();
		Assert.Equal(10, listed.Count);
		Assert.Equal(Texts.Order(), listed.Order());
		Assert.False(File.Exists(LegacyPath(rig)));
		Assert.Equal(10, Assert.Single(rig.Events.OfType<LegacyNotesImported>()).Count);
	}

	// Fix round 1 (S2): every "- " line is a note now, dated or not. What cannot be read is a line with no text at all.
	[Theory]
	[InlineData("- 2025-07-05 09:20 · ")]
	[InlineData("- 2025-07-05 09:20 ·    ")]
	[InlineData("- ")]
	[InlineData("-    ")]
	public async Task A_line_with_the_dash_and_no_text_at_all_cannot_be_read_and_keeps_the_file(string unreadable)
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, [.. AllLines(), unreadable]);

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Equal(10, imported.Imported);
		Assert.Equal(10, (await rig.StatusAsync()).Notes);
		Assert.True(File.Exists(LegacyPath(rig)));
		Assert.Single(rig.Events.OfType<LegacyImportFailed>());
		Assert.DoesNotContain(rig.Events, e => e is LegacyNotesImported);
	}

	// ---- again and again ----

	[Fact]
	public async Task A_second_run_on_a_file_that_was_kept_creates_no_duplicates()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		var lines = AllLines();
		lines[2] = "- "; // no text at all
		WriteLegacy(rig, lines);

		var first = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));
		var second = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));
		var third = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Equal((9, 0, 0), (first.Imported, second.Imported, third.Imported));
		Assert.Equal(9, (await rig.StatusAsync()).Notes);
		Assert.True(File.Exists(LegacyPath(rig)));
	}

	[Fact]
	public async Task A_file_that_comes_back_after_a_crash_between_commit_and_delete_creates_no_duplicates()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, AllLines());
		await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));
		Assert.False(File.Exists(LegacyPath(rig)));

		// As if the program had stopped after the commit and before the delete: the same file is there at the next start.
		WriteLegacy(rig, AllLines());
		var again = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Null(again.Problem);
		Assert.Equal(0, again.Imported);
		Assert.Equal(Texts, await rig.TextsAsync());
		Assert.False(File.Exists(LegacyPath(rig)));
	}

	[Fact]
	public async Task The_same_text_at_two_times_is_two_notes_and_the_same_line_twice_is_one()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, [LineOf(0), $"- {LocalTime(5):yyyy-MM-dd HH:mm} · {Texts[0]}", LineOf(2), LineOf(2)]);

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Equal(3, imported.Imported);
		Assert.Equal([Texts[0], Texts[2], Texts[0]], await rig.TextsAsync());
		Assert.False(File.Exists(LegacyPath(rig)));
	}

	[Fact]
	public async Task Two_programs_moving_the_same_file_at_the_same_time_create_no_duplicates()
	{
		// For example the app and a second client started on the same data folder: each has its own connection to the file.
		for (var round = 0; round < 10; round++)
		{
			using var rig = new MemoryRig(withEmbedder: false);
			using var second = new MemoryHub(rig.Folder, () => null, VectorBackend.Blob, rig.Clock);
			WriteLegacy(rig, AllLines());
			var path = LegacyPath(rig);

			var results = await Task.WhenAll(
				Record.ExceptionAsync(() => rig.SendAsync(new ImportLegacyNotes(path))),
				Record.ExceptionAsync(() => second.SendAsync(new ImportLegacyNotes(path))));

			Assert.All(results, error => Assert.Null(error)); // a problem is a Problem text, never an exception
			Assert.Equal(Texts, await rig.TextsAsync());
			Assert.False(File.Exists(path));
		}
	}

	// ---- a fault: all or nothing, and the file stays ----

	[Theory]
	[InlineData(0)]
	[InlineData(6)]
	[InlineData(9)] // the last line fails to insert: the nine before it must not stay, and the file must survive
	public async Task A_fault_while_storing_rolls_everything_back_and_keeps_the_file(int failingLine)
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SendAsync(new ListMemories()); // creates the file, so a trigger can be added
		rig.Exec($"CREATE TRIGGER fail_note BEFORE INSERT ON notes WHEN NEW.text = '{Texts[failingLine]}' BEGIN SELECT RAISE(ABORT, 'injected failure'); END");
		WriteLegacy(rig, AllLines());

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.NotNull(imported.Problem);
		Assert.Contains("injected failure", imported.Problem);
		Assert.Equal(0, imported.Imported);
		Assert.Equal(0, rig.Scalar("SELECT count(*) FROM notes"));
		Assert.True(File.Exists(LegacyPath(rig)));
		Assert.Single(rig.Events.OfType<LegacyImportFailed>());
		Assert.DoesNotContain(rig.Events, e => e is LegacyNotesImported);

		// The fault is gone: the next run (the next start) moves everything and only then deletes the file.
		rig.Exec("DROP TRIGGER fail_note");
		var retried = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));
		Assert.Null(retried.Problem);
		Assert.Equal(10, retried.Imported);
		Assert.Equal(Texts, await rig.TextsAsync());
		Assert.False(File.Exists(LegacyPath(rig)));
	}

	[Fact]
	public async Task The_file_is_deleted_only_after_the_notes_are_committed()
	{
		using var rig = new MemoryRig();
		WriteLegacy(rig, AllLines());
		var path = LegacyPath(rig);
		var atEmbedding = new List<(bool FileExists, long Committed)>();
		rig.Hashing.Override = (_, _) =>
		{
			lock (atEmbedding)
				atEmbedding.Add((File.Exists(path), rig.Scalar("SELECT count(*) FROM notes")));
			return null; // the words are hashed as usual
		};
		(bool FileExists, long Committed)? atAnnouncement = null;
		rig.Hub.Published += e =>
		{
			if (e is LegacyNotesImported)
				atAnnouncement = (File.Exists(path), rig.Scalar("SELECT count(*) FROM notes"));
		};

		await rig.SendAsync(new ImportLegacyNotes(path));

		// While the vectors were made nothing was committed yet, and the file was still there.
		Assert.Equal(10, atEmbedding.Count);
		Assert.All(atEmbedding, step => Assert.Equal((true, 0L), step));
		// When the import is announced, the notes are committed and the file is gone.
		Assert.Equal((false, 10L), atAnnouncement);
	}

	// ---- vectors ----

	[Fact]
	public async Task With_a_ready_embedder_the_imported_notes_get_vectors()
	{
		using var rig = new MemoryRig();
		WriteLegacy(rig, AllLines());

		await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		var status = await rig.StatusAsync();
		Assert.Equal((10, 0, 64, "hash-64"), (status.Notes, status.MissingVectors, status.Dimension, status.StoredModelId));
		Assert.Equal(10, rig.Scalar("SELECT count(*) FROM note_blob"));
		Assert.Equal(Texts.Select(t => $"Passage:{t}"), rig.Hashing.Calls.Select(c => $"{c.Kind}:{c.Text}"));
		Assert.Equal(["My cat is called Mimi"], (await rig.SendAsync(new SearchMemory("Mimi"))).Hits.Select(h => h.Text));
	}

	[Fact]
	public async Task With_a_model_that_is_not_ready_the_notes_are_stored_without_vectors_and_filled_in_later()
	{
		using var rig = new MemoryRig();
		rig.Hashing.ReturnNull = true;
		WriteLegacy(rig, AllLines());

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Equal(10, imported.Imported);
		Assert.False(File.Exists(LegacyPath(rig))); // no vector is not a failure: the notes are stored
		Assert.Equal(10, rig.Scalar("SELECT count(*) FROM notes WHERE embedded = 0"));
		Assert.Equal(10, (await rig.StatusAsync()).MissingVectors);
		Assert.Equal(["I like green tea"], (await rig.SendAsync(new SearchMemory("green"))).Hits.Select(h => h.Text));

		rig.Hashing.ReturnNull = false;
		Assert.Equal(10, (await rig.SendAsync(new ReindexMemory())).Embedded);
		Assert.Equal(0, (await rig.StatusAsync()).MissingVectors);
	}

	[Fact]
	public async Task A_model_that_gives_out_halfway_leaves_the_rest_without_vectors_but_every_note_is_stored()
	{
		using var rig = new MemoryRig();
		var made = 0;
		rig.Hashing.Override = (_, _) =>
		{
			if (Interlocked.Increment(ref made) == 4)
				rig.Hashing.Throw = true; // the fifth call fails
			return null;
		};
		WriteLegacy(rig, AllLines());

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Equal(10, imported.Imported);
		Assert.False(File.Exists(LegacyPath(rig)));
		Assert.Equal(Texts, await rig.TextsAsync());
		var status = await rig.StatusAsync();
		Assert.Equal((10, 6), (status.Notes, status.MissingVectors));
		Assert.Equal(4, rig.Scalar("SELECT count(*) FROM note_blob"));
	}

	// ---- a new client moves the file by itself ----

	[Fact]
	public async Task A_new_client_moves_memory_md_into_the_database_and_deletes_it()
	{
		await WithClientFolder(async (data, open) =>
		{
			var legacy = Path.Combine(data, "memory.md");
			Directory.CreateDirectory(data);
			await File.WriteAllLinesAsync(legacy, AllLines()[..3]);

			await using var client = open();
			await MemoryRig.EventuallyAsync(() => !File.Exists(legacy), "memory.md to be moved and deleted");

			var listed = await client.Memory.SendAsync(new ListMemories());
			Assert.Equal(Texts[..3], listed.Hits.Select(h => h.Text));
			Assert.Equal(AllLines()[..3], listed.Hits.Select(h => h.Line));
			// The old notes are there for the tools and commands too.
			Assert.Contains("3 saved note(s):", await client.CallToolAsync("recall", "{}"));
			Assert.StartsWith("3 note(s):", (await client.Commands.First(c => c.Name == "memory").Run(new CommandContext(client, "", default))).Output);
		});
	}

	[Fact]
	public async Task A_new_client_keeps_memory_md_when_a_line_cannot_be_read()
	{
		await WithClientFolder(async (data, open) =>
		{
			var legacy = Path.Combine(data, "memory.md");
			Directory.CreateDirectory(data);
			var lines = AllLines()[..3];
			lines[1] = "- 2025-07-02 09:08 · "; // a date and no text
			await File.WriteAllLinesAsync(legacy, lines);

			await using var client = open();
			// The startup import is awaited (fix round 1, S3), so there is no polling and no sleeping here.
			await client.WaitForLegacyImportAsync();
			var again = await client.Memory.SendAsync(new ImportLegacyNotes(legacy));

			Assert.Equal(0, again.Imported);
			Assert.True(File.Exists(legacy));
			Assert.Equal([Texts[0], Texts[2]], (await client.Memory.SendAsync(new ListMemories())).Hits.Select(h => h.Text));
		});
	}

	// ---- fix round 1, S1: what was moved stays moved ----

	[Fact]
	public async Task A_note_forgotten_after_a_partial_import_stays_forgotten_when_the_import_runs_again()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, [.. AllLines(), "- "]); // the last line has no text, so the file is kept and the import is retried
		var path = LegacyPath(rig);
		var first = await rig.SendAsync(new ImportLegacyNotes(path));
		Assert.Equal(10, first.Imported);
		Assert.True(File.Exists(path));

		Assert.True((await rig.SendAsync(new ForgetMemory(1))).Forgotten);
		var second = await rig.SendAsync(new ImportLegacyNotes(path));
		var third = await rig.SendAsync(new ImportLegacyNotes(path));

		Assert.Equal((0, 0), (second.Imported, third.Imported));
		Assert.Equal(Texts[1..], await rig.TextsAsync()); // note 1 is gone for good, and nothing was added twice
		Assert.True(File.Exists(path));
	}

	[Fact]
	public async Task A_note_replaced_after_a_partial_import_is_not_brought_back_by_the_next_import()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, [.. AllLines(), "- "]);
		var path = LegacyPath(rig);
		await rig.SendAsync(new ImportLegacyNotes(path));

		// The user says the same thing again: the old record (with its old time) is replaced by a new one.
		var replaced = await rig.SendAsync(new SaveMemory(Texts[2]));
		var again = await rig.SendAsync(new ImportLegacyNotes(path));

		Assert.True(replaced.Updated);
		Assert.Equal(0, again.Imported);
		var texts = await rig.TextsAsync();
		Assert.Equal(10, texts.Count);
		Assert.Equal(1, texts.Count(t => t == Texts[2]));
	}

	[Fact]
	public async Task When_every_moved_note_was_forgotten_a_retry_adds_nothing()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, [.. AllLines(), "- "]);
		var path = LegacyPath(rig);
		await rig.SendAsync(new ImportLegacyNotes(path));
		for (var i = 0; i < 10; i++)
			Assert.True((await rig.SendAsync(new ForgetMemory(1))).Forgotten);

		var again = await rig.SendAsync(new ImportLegacyNotes(path));

		Assert.Equal(0, again.Imported);
		Assert.Equal(0, (await rig.StatusAsync()).Notes);
	}

	[Fact]
	public async Task The_record_of_moved_lines_survives_a_successful_import_so_a_restored_old_file_does_not_bring_back_forgotten_notes()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, AllLines());
		var path = LegacyPath(rig);
		var first = await rig.SendAsync(new ImportLegacyNotes(path));
		Assert.Equal(10, first.Imported);
		Assert.False(File.Exists(path));
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM meta WHERE key = 'legacy_moved'")); // the record stays after the file is gone

		Assert.True((await rig.SendAsync(new ForgetMemory(3))).Forgotten);
		WriteLegacy(rig, AllLines()); // an old copy of memory.md comes back (a backup restored, a sync client)
		var again = await rig.SendAsync(new ImportLegacyNotes(path));

		Assert.Equal(0, again.Imported);
		Assert.Equal(Texts.Where((_, i) => i != 2), await rig.TextsAsync());
		Assert.False(File.Exists(path)); // every line was moved once, so the restored file is deleted again
		Assert.Equal(2, rig.Events.OfType<LegacyNotesImported>().Count());
	}

	[Fact]
	public async Task A_fault_that_rolls_the_import_back_does_not_mark_any_line_as_moved()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SendAsync(new ListMemories());
		rig.Exec($"CREATE TRIGGER fail_note BEFORE INSERT ON notes WHEN NEW.text = '{Texts[9]}' BEGIN SELECT RAISE(ABORT, 'injected failure'); END");
		WriteLegacy(rig, AllLines());
		var path = LegacyPath(rig);
		Assert.NotNull((await rig.SendAsync(new ImportLegacyNotes(path))).Problem);

		// If the rolled-back lines had been recorded as moved, this retry would skip them and lose them when the file is deleted.
		rig.Exec("DROP TRIGGER fail_note");
		var retried = await rig.SendAsync(new ImportLegacyNotes(path));

		Assert.Equal(10, retried.Imported);
		Assert.Equal(Texts, await rig.TextsAsync());
		Assert.False(File.Exists(path));
	}

	// ---- fix round 1, S2: a line without a readable date is still a note ----

	// Fix round 2 (S2, residual): the text is cut at the first " · " ONLY when what comes before it is a date that parses. In every other line a
	// " · " belongs to the note, so the whole line body is the text (the old expectations for the three rows with a " · " cut it).
	[Theory]
	[InlineData("- buy milk", "buy milk")]
	[InlineData("- buy milk · eggs", "buy milk · eggs")]
	[InlineData("- 2025-07-05 09:20 no separator and no dot", "2025-07-05 09:20 no separator and no dot")]
	[InlineData("- yesterday · a note without a date", "yesterday · a note without a date")]
	[InlineData("- 2025-13-45 99:99 · an impossible date", "2025-13-45 99:99 · an impossible date")]
	[InlineData("- 2025-07-05 9:20 · an hour with one digit", "2025-07-05 9:20 · an hour with one digit")]
	[InlineData("- 2025-07-05 09:20· no space before the dot", "2025-07-05 09:20· no space before the dot")]
	public async Task A_line_without_a_readable_date_is_imported_with_the_last_write_time_of_the_file_and_the_file_is_deleted(string line, string expectedText)
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, [.. AllLines()[..2], line, .. AllLines()[2..4]]);
		var written = new DateTime(2025, 8, 1, 12, 0, 0, DateTimeKind.Utc);
		File.SetLastWriteTimeUtc(LegacyPath(rig), written);

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Null(imported.Problem);
		Assert.Equal(5, imported.Imported);
		var listed = await rig.SendAsync(new ListMemories());
		var undated = Assert.Single(listed.Hits, h => h.Text == expectedText);
		Assert.Equal(new DateTimeOffset(written), undated.CreatedAt);
		// The dated lines around it keep their own times.
		Assert.Equal(Enumerable.Range(0, 4).Select(UtcOf), listed.Hits.Where(h => h.Text != expectedText).Select(h => h.CreatedAt));
		Assert.False(File.Exists(LegacyPath(rig)));
		Assert.Equal(5, Assert.Single(rig.Events.OfType<LegacyNotesImported>()).Count);
		Assert.DoesNotContain(rig.Events, e => e is LegacyImportFailed);
	}

	[Fact]
	public async Task A_dated_line_cuts_only_the_date_and_keeps_every_later_separator_in_the_text()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, ["- 2025-07-05 09:20 · dated · with a dot · and another"]);

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Equal(1, imported.Imported);
		var note = Assert.Single((await rig.SendAsync(new ListMemories())).Hits);
		Assert.Equal("dated · with a dot · and another", note.Text);
		Assert.Equal(new DateTimeOffset(new DateTime(2025, 7, 5, 9, 20, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2025, 7, 5, 9, 20, 0))), note.CreatedAt);
		Assert.False(File.Exists(LegacyPath(rig)));
	}

	[Fact]
	public async Task A_note_with_a_dot_separator_in_it_keeps_its_whole_text_and_is_imported_once_also_when_the_file_is_edited()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, ["- buy milk · eggs", "- "]); // the second line has no text, so the file is kept and the import runs again
		var path = LegacyPath(rig);
		File.SetLastWriteTimeUtc(path, new DateTime(2025, 8, 1, 12, 0, 0, DateTimeKind.Utc));
		var first = await rig.SendAsync(new ImportLegacyNotes(path));

		File.SetLastWriteTimeUtc(path, new DateTime(2025, 9, 9, 9, 9, 9, DateTimeKind.Utc)); // the file was edited
		var second = await rig.SendAsync(new ImportLegacyNotes(path));

		Assert.Equal((1, 0), (first.Imported, second.Imported));
		Assert.Equal(["buy milk · eggs"], await rig.TextsAsync());
		Assert.True(File.Exists(path));
		WriteLegacy(rig, ["- buy milk · eggs"]); // the empty line is removed
		var third = await rig.SendAsync(new ImportLegacyNotes(path));
		Assert.Equal(0, third.Imported);
		Assert.Equal(["buy milk · eggs"], await rig.TextsAsync());
		Assert.False(File.Exists(path));
	}

	[Fact]
	public async Task A_date_with_a_dot_and_no_text_is_still_unreadable_and_keeps_the_file_even_next_to_whole_text_lines()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, ["- buy milk · eggs", "- 2025-07-05 09:20 · ", "- yesterday · a note"]);

		var imported = await rig.SendAsync(new ImportLegacyNotes(LegacyPath(rig)));

		Assert.Equal(2, imported.Imported);
		Assert.Equal(["buy milk · eggs", "yesterday · a note"], (await rig.TextsAsync()).Order());
		Assert.True(File.Exists(LegacyPath(rig)));
		Assert.Contains("Lines 2 ", Assert.Single(rig.Events.OfType<LegacyImportFailed>()).Reason);
	}

	[Fact]
	public async Task An_undated_line_is_not_added_again_when_the_file_is_edited_between_two_runs()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		WriteLegacy(rig, ["- buy milk", "- "]); // the second line keeps the file, so the import runs again
		var path = LegacyPath(rig);
		File.SetLastWriteTimeUtc(path, new DateTime(2025, 8, 1, 12, 0, 0, DateTimeKind.Utc));
		var first = await rig.SendAsync(new ImportLegacyNotes(path));

		// The user edits the file, so its write time (the time of the undated note) is another one now.
		File.SetLastWriteTimeUtc(path, new DateTime(2025, 9, 9, 9, 9, 9, DateTimeKind.Utc));
		var second = await rig.SendAsync(new ImportLegacyNotes(path));

		Assert.Equal((1, 0), (first.Imported, second.Imported));
		Assert.Equal(["buy milk"], await rig.TextsAsync());
		Assert.True(File.Exists(path));

		// And once it was forgotten it stays forgotten, then fixing the line lets the file go.
		Assert.True((await rig.SendAsync(new ForgetMemory(1))).Forgotten);
		File.SetLastWriteTimeUtc(path, new DateTime(2025, 10, 10, 10, 10, 10, DateTimeKind.Utc));
		Assert.Equal(0, (await rig.SendAsync(new ImportLegacyNotes(path))).Imported);
		WriteLegacy(rig, ["- buy milk"]);
		Assert.Equal(0, (await rig.SendAsync(new ImportLegacyNotes(path))).Imported);
		Assert.Empty(await rig.TextsAsync());
		Assert.False(File.Exists(path));
	}

	[Fact]
	public async Task Undated_and_dated_lines_of_a_client_start_are_all_moved_and_listed_by_the_first_command()
	{
		await WithClientFolder(async (data, open) =>
		{
			var legacy = Path.Combine(data, "memory.md");
			Directory.CreateDirectory(data);
			await File.WriteAllLinesAsync(legacy, [LineOf(0), "- an undated note", LineOf(1)]);

			await using var client = open();
			var output = (await client.Commands.First(c => c.Name == "memory").Run(new CommandContext(client, "", default))).Output;

			Assert.StartsWith("3 note(s):", output);
			Assert.Contains("an undated note", output);
			Assert.Contains(LineOf(0), output);
			await client.WaitForLegacyImportAsync();
			Assert.False(File.Exists(legacy));
		});
	}

	// ---- fix round 1, S3: the first command and the end of the program wait for the move ----

	static string[] ManyDatedLines(int count) => [.. Enumerable.Range(0, count).Select(i =>
		$"- {new DateTime(2025, 7, 1, 0, 0, 0).AddMinutes(i * 7).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} · old fact {i} about topic{i % 40} and person{i % 17}")];

	[Fact]
	public async Task The_first_memory_command_right_after_creating_the_client_already_lists_the_old_notes()
	{
		for (var round = 0; round < 5; round++)
		{
			await WithClientFolder(async (data, open) =>
			{
				var legacy = Path.Combine(data, "memory.md");
				Directory.CreateDirectory(data);
				await File.WriteAllLinesAsync(legacy, ManyDatedLines(150));

				await using var client = open();
				var output = (await client.Commands.First(c => c.Name == "memory").Run(new CommandContext(client, "", default))).Output;

				Assert.StartsWith("150 note(s):", output);
				Assert.False(File.Exists(legacy)); // the command waited until the move was complete
			});
		}
	}

	[Fact]
	public async Task The_first_recall_right_after_creating_the_client_already_finds_the_old_notes()
	{
		for (var round = 0; round < 5; round++)
		{
			await WithClientFolder(async (data, open) =>
			{
				var legacy = Path.Combine(data, "memory.md");
				Directory.CreateDirectory(data);
				await File.WriteAllLinesAsync(legacy, ManyDatedLines(20));

				await using var client = open();
				var all = await client.CallToolAsync("recall", "{}");
				Assert.True(all is not null && all.StartsWith("20 saved note(s):", StringComparison.Ordinal), $"round {round}: {all?[..Math.Min(all.Length, 160)]}");
			});
		}
		await WithClientFolder(async (data, open) =>
		{
			Directory.CreateDirectory(data);
			await File.WriteAllLinesAsync(Path.Combine(data, "memory.md"), ManyDatedLines(20));

			await using var client = open();
			var one = await client.CallToolAsync("recall", """{"query":"topic7"}""");

			Assert.StartsWith("1 saved note(s):", one);
			Assert.EndsWith("old fact 7 about topic7 and person7", one);
		});
	}

	[Fact]
	public async Task The_first_question_right_after_creating_the_client_has_the_old_notes_in_the_system_prompt()
	{
		await WithClientFolder(async (data, unused) =>
		{
			Directory.CreateDirectory(data);
			await File.WriteAllLinesAsync(Path.Combine(data, "memory.md"), AllLines()[..3]);
			var chat = new RecordingChat();
			await using var client = new AgentClient(new AgentClientOptions { ChatClient = chat, DataPath = data, WorkspacePath = Path.Combine(data, "workspace") });

			await foreach (var _ in client.QueryAsync("Tell me a story about the forest and its dragons."))
			{
			}

			var prompt = Assert.Single(chat.Instructions)!;
			Assert.Contains($"- {Texts[0]}\n- {Texts[1]}\n- {Texts[2]}", prompt);
		});
	}

	[Fact]
	public async Task Disposing_the_client_right_after_creating_it_completes_the_move_or_leaves_the_file_intact_and_never_hangs()
	{
		for (var round = 0; round < 5; round++)
		{
			await WithClientFolder(async (data, open) =>
			{
				var legacy = Path.Combine(data, "memory.md");
				Directory.CreateDirectory(data);
				await File.WriteAllLinesAsync(legacy, ManyDatedLines(100));

				var client = open();
				await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

				using var hub = new MemoryHub(data, () => null, VectorBackend.Blob, TimeProvider.System);
				if (File.Exists(legacy))
					await hub.SendAsync(new ImportLegacyNotes(legacy)); // the file was left alone: the next start finishes the job
				var listed = await hub.SendAsync(new ListMemories());
				Assert.Equal(100, listed.Total); // all there, none twice
				Assert.Equal(100, listed.Hits.Select(h => h.Text).Distinct().Count());
				Assert.False(File.Exists(legacy));
			});
		}
	}

	[Fact]
	public async Task A_move_that_is_stuck_makes_the_wait_end_after_a_few_seconds_and_the_file_survives_until_the_notes_file_is_free()
	{
		await WithClientFolder(async (data, open) =>
		{
			var legacy = Path.Combine(data, "memory.md");
			Directory.CreateDirectory(data);
			await File.WriteAllLinesAsync(legacy, AllLines());
			// Another program holds the notes file for writing (the real wait of SQLite is longer than the bound under test).
			using (var seed = new MemoryHub(data, () => null, VectorBackend.Blob, TimeProvider.System))
				await seed.SendAsync(new ListMemories());
			using var blocker = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(data, "memory.db")};Pooling=False");
			blocker.Open();
			using (var begin = blocker.CreateCommand())
			{
				begin.CommandText = "BEGIN EXCLUSIVE";
				begin.ExecuteNonQuery();
			}

			var client = open();
			var watch = Stopwatch.StartNew();
			var error = await Record.ExceptionAsync(() => client.WaitForLegacyImportAsync());
			watch.Stop();

			Assert.Null(error); // the wait never throws
			Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"The wait for a stuck move took {watch.Elapsed.TotalSeconds:0.0} s; it must be bounded (about 5 s).");
			Assert.True(File.Exists(legacy));

			// The other program lets go: the move (still running in the background) finishes, and the client closes cleanly.
			using (var release = blocker.CreateCommand())
			{
				release.CommandText = "ROLLBACK";
				release.ExecuteNonQuery();
			}
			await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
			using var hub = new MemoryHub(data, () => null, VectorBackend.Blob, TimeProvider.System);
			if (File.Exists(legacy))
				await hub.SendAsync(new ImportLegacyNotes(legacy)); // the move was given up: the next start completes it
			Assert.Equal(Texts, (await hub.SendAsync(new ListMemories())).Hits.Select(h => h.Text));
			Assert.False(File.Exists(legacy));
		});
	}

	static async Task WithClientFolder(Func<string, Func<AgentClient>, Task> body)
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-legacy-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			await body(data, () => new AgentClient(new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = data, WorkspacePath = Path.Combine(data, "workspace") }));
		}
		finally
		{
			try
			{
				if (Directory.Exists(data))
					Directory.Delete(data, true);
			}
			catch (IOException)
			{
				// A temporary folder left behind does not fail a test.
			}
		}
	}
}
