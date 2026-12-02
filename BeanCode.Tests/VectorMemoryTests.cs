using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Globalization;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The behavior of the vector memory through its public door, <see cref="MemoryHub"/>: a note goes in, is found by meaning or by words, listed
/// and forgotten. Most cases run on the managed blob store with the fake hashing embedder (they run on every platform); the sqlite-vec
/// specifics are in <see cref="SqliteVecStoreTests"/>, the migration in <see cref="LegacyImportTests"/>.
/// </summary>
public class VectorMemoryTests
{
	const string HomeNote = "I live in Da Lat";
	const string CatNote = "My cat is called Mimi";
	const string TeaNote = "I like green tea";

	// ---- smoke ----

	[Fact]
	public async Task A_note_is_saved_found_by_meaning_listed_and_forgotten()
	{
		foreach (var backend in Backends())
		{
			// Three-dimensional vectors chosen by hand: the home note and the question point nearly the same way.
			var embedder = new HashingEmbedder
			{
				Override = (text, _) => text switch
				{
					HomeNote => [1f, 0f, 0f],
					CatNote => [0f, 1f, 0f],
					TeaNote => [0f, 0f, 1f],
					_ => [0.95f, 0.1f, 0f],
				},
			};
			await WithHub(backend, embedder, async hub =>
			{
				foreach (var note in new[] { HomeNote, CatNote, TeaNote })
					Assert.Null((await hub.SendAsync(new SaveMemory(note))).Problem);

				var status = await hub.SendAsync(new GetMemoryStatus());
				Assert.Equal(backend == VectorBackend.SqliteVec ? "sqlite-vec" : "blob", status.Store);
				Assert.Equal((3, 0), (status.Notes, status.MissingVectors));

				var found = await hub.SendAsync(new SearchMemory("where is my place?"));
				var hit = Assert.Single(found.Hits);
				Assert.Equal(HomeNote, hit.Text);
				Assert.Equal(1, hit.Number);
				Assert.Equal(3, found.Total);

				var all = await hub.SendAsync(new ListMemories());
				Assert.Equal([HomeNote, CatNote, TeaNote], all.Hits.Select(h => h.Text));

				var forgotten = await hub.SendAsync(new ForgetMemory(1));
				Assert.True(forgotten.Forgotten);
				Assert.Equal(2, forgotten.Count);
				Assert.Empty((await hub.SendAsync(new SearchMemory("where is my place?"))).Hits);
				Assert.Equal([CatNote, TeaNote], (await hub.SendAsync(new ListMemories())).Hits.Select(h => h.Text));
			});
		}
	}

	/// <summary>The managed store everywhere, and sqlite-vec where its library loads.</summary>
	static IEnumerable<VectorBackend> Backends()
	{
		yield return VectorBackend.Blob;
		if (VectorStoreFactory.IsSqliteVecAvailable())
			yield return VectorBackend.SqliteVec;
	}

	static async Task WithHub(VectorBackend backend, HashingEmbedder embedder, Func<MemoryHub, Task> body)
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-vector-memory-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			using var hub = new MemoryHub(data, () => embedder, backend, TimeProvider.System);
			await body(hub);
		}
		finally
		{
			if (Directory.Exists(data))
				Directory.Delete(data, true);
		}
	}

	// ---- search by words (no embedder) ----

	[Fact]
	public async Task Without_an_embedder_notes_are_found_by_words_only()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync(HomeNote, CatNote, TeaNote);

		var cat = await rig.SendAsync(new SearchMemory("where is my cat?"));

		Assert.Null(cat.Problem);
		Assert.Equal([CatNote], cat.Hits.Select(h => h.Text));
		Assert.Equal(3, cat.Total);
		Assert.All(cat.Hits, hit => Assert.Equal(0, hit.Score));
		// Meaning is not guessed: a question that shares no word with a note finds nothing.
		Assert.Empty((await rig.SendAsync(new SearchMemory("where is my home"))).Hits);
	}

	[Fact]
	public async Task Word_matching_ignores_case_and_returns_matches_oldest_first()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync("Tea in the morning", "I drink coffee", "Green TEA after lunch");

		var found = await rig.SendAsync(new SearchMemory("tea"));

		Assert.Equal(["Tea in the morning", "Green TEA after lunch"], found.Hits.Select(h => h.Text));
		Assert.Equal([1, 3], found.Hits.Select(h => h.Number));
		Assert.Equal(["Green TEA after lunch"], (await rig.SendAsync(new SearchMemory("AFTER"))).Hits.Select(h => h.Text));
	}

	[Fact]
	public async Task Accented_vietnamese_notes_are_matched_case_insensitively()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync("Tôi sống ở Đà Lạt", "Tôi thích trà xanh");

		Assert.Equal(["Tôi sống ở Đà Lạt"], (await rig.SendAsync(new SearchMemory("đà lạt"))).Hits.Select(h => h.Text));
		Assert.Equal(["Tôi thích trà xanh"], (await rig.SendAsync(new SearchMemory("TRÀ"))).Hits.Select(h => h.Text));
		Assert.Equal(2, (await rig.SendAsync(new SearchMemory("tôi"))).Hits.Count);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("is it?")]
	[InlineData("Da")]
	public async Task A_query_without_a_word_longer_than_two_characters_returns_every_note_and_embeds_nothing(string? query)
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote, CatNote, TeaNote);
		var callsAfterSaving = rig.Hashing.Calls.Count;

		var found = await rig.SendAsync(new SearchMemory(query));

		Assert.Equal([HomeNote, CatNote, TeaNote], found.Hits.Select(h => h.Text));
		Assert.Equal([1, 2, 3], found.Hits.Select(h => h.Number));
		Assert.Equal(3, found.Total);
		Assert.Equal(callsAfterSaving, rig.Hashing.Calls.Count);
	}

	[Fact]
	public async Task Matching_is_on_the_note_text_and_not_on_its_date()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync(HomeNote);

		var found = await rig.SendAsync(new SearchMemory("2026"));

		Assert.Empty(found.Hits);
		Assert.Equal(1, found.Total);
	}

	[Fact]
	public async Task A_store_without_sqlite_vec_returns_correct_keyword_results_even_for_notes_with_vectors()
	{
		using var rig = new MemoryRig(VectorBackend.Blob);
		await rig.SaveAllAsync(HomeNote, CatNote, TeaNote);

		var found = await rig.SendAsync(new SearchMemory("green"));

		Assert.Equal([TeaNote], found.Hits.Select(h => h.Text));
		var status = await rig.StatusAsync();
		Assert.Equal("blob", status.Store);
		// The managed store never touches the native library: its table is an ordinary one.
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM sqlite_master WHERE name = 'note_blob'"));
		Assert.Equal(0, rig.Scalar("SELECT count(*) FROM sqlite_master WHERE name = 'note_vec'"));
	}

	// ---- search by meaning ----

	[Fact]
	public async Task Search_ranks_by_meaning_best_first_and_drops_notes_below_the_minimum()
	{
		// All vectors lie in one plane, so their cosine to the question (1, 0, 0) is exactly the number given.
		var vectors = new Dictionary<string, float[]>
		{
			["weak"] = MemoryRig.Angle(0.6),
			["strong"] = MemoryRig.Angle(0.96),
			["medium"] = MemoryRig.Angle(0.8),
			["unrelated"] = MemoryRig.Angle(0.0),
			["compass heading"] = MemoryRig.Angle(1.0),
		};
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors, duplicate: 0.999, minimum: 0.5) };
		await rig.SaveAllAsync("weak", "strong", "medium", "unrelated");

		var found = await rig.SendAsync(new SearchMemory("compass heading"));

		Assert.Equal(["strong", "medium", "weak"], found.Hits.Select(h => h.Text));
		Assert.Equal([2, 3, 1], found.Hits.Select(h => h.Number));
		Assert.Equal(0.96, found.Hits[0].Score, 3);
		Assert.Equal(0.8, found.Hits[1].Score, 3);
		Assert.Equal(0.6, found.Hits[2].Score, 3);
		Assert.Equal(4, found.Total);
	}

	[Fact]
	public async Task The_limit_bounds_only_the_matches_by_meaning()
	{
		var vectors = new Dictionary<string, float[]>
		{
			["weak"] = MemoryRig.Angle(0.6),
			["strong"] = MemoryRig.Angle(0.96),
			["medium"] = MemoryRig.Angle(0.8),
			["compass heading"] = MemoryRig.Angle(1.0),
		};
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors, duplicate: 0.999) };
		await rig.SaveAllAsync("weak", "strong", "medium");

		var found = await rig.SendAsync(new SearchMemory("compass heading", Limit: 2));

		Assert.Equal(["strong", "medium"], found.Hits.Select(h => h.Text));
	}

	[Fact]
	public async Task Matches_by_words_come_first_then_matches_by_meaning_without_repeats()
	{
		var vectors = new Dictionary<string, float[]>
		{
			["weak"] = MemoryRig.Angle(0.6),
			["strong"] = MemoryRig.Angle(0.96),
			["compass rose"] = MemoryRig.Angle(0.9),
			["compass heading"] = MemoryRig.Angle(1.0),
		};
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors, duplicate: 0.999) };
		await rig.SaveAllAsync("weak", "strong", "compass rose");

		var found = await rig.SendAsync(new SearchMemory("compass heading"));

		// "compass rose" holds the word, so it leads with no score; it is also close in meaning but is listed once.
		Assert.Equal(["compass rose", "strong", "weak"], found.Hits.Select(h => h.Text));
		Assert.Equal(0, found.Hits[0].Score);
		Assert.True(found.Hits[1].Score > found.Hits[2].Score);
	}

	[Fact]
	public async Task The_hashing_embedder_finds_a_note_that_shares_only_short_words_with_the_question()
	{
		// The word rule ignores words of one or two letters, the embedder does not: a hit here can only come from meaning.
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("go on up in to it so we do", "completely different words appear here");

		var found = await rig.SendAsync(new SearchMemory("xyz go on up in to it so we do"));

		Assert.Equal(["go on up in to it so we do"], found.Hits.Select(h => h.Text));
		Assert.True(found.Hits[0].Score >= 0.5);
	}

	[Fact]
	public async Task A_note_is_embedded_as_a_passage_and_a_question_as_a_query()
	{
		using var rig = new MemoryRig();

		await rig.SendAsync(new SaveMemory(HomeNote));
		await rig.SendAsync(new SearchMemory("where do I live?"));

		Assert.Equal(["Passage:I live in Da Lat", "Query:where do I live?"], rig.Hashing.Calls.Select(c => $"{c.Kind}:{c.Text}"));
	}

	[Fact]
	public async Task Listing_forgetting_and_reading_the_status_never_embed_anything()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote, CatNote);
		var callsAfterSaving = rig.Hashing.Calls.Count;

		await rig.SendAsync(new ListMemories());
		await rig.SendAsync(new GetRecentMemories(300));
		await rig.SendAsync(new GetMemoryStatus());
		await rig.SendAsync(new ForgetMemory(1));

		Assert.Equal(callsAfterSaving, rig.Hashing.Calls.Count);
	}

	[Fact]
	public async Task A_search_with_a_failing_embedder_still_returns_the_word_matches()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote, CatNote);
		rig.Hashing.Throw = true;

		var found = await rig.SendAsync(new SearchMemory("Mimi"));

		Assert.Null(found.Problem);
		Assert.Equal([CatNote], found.Hits.Select(h => h.Text));
	}

	// ---- saving: the three branches ----

	[Theory]
	[InlineData(0.45, false, false)] // clearly different: added, nothing named
	[InlineData(0.55, false, true)]  // related (at or above the minimum, below the duplicate level): added and named
	[InlineData(0.85, false, true)]
	[InlineData(0.93, true, false)]  // the same fact: replaces the old note
	[InlineData(0.99, true, false)]
	public async Task Save_adds_names_a_related_note_or_replaces_a_duplicate_by_similarity(double cosine, bool updated, bool related)
	{
		var vectors = new Dictionary<string, float[]> { [HomeNote] = [1f, 0f, 0f], ["Another note"] = MemoryRig.Angle(cosine) };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors, duplicate: 0.9, minimum: 0.5) };
		await rig.SaveAllAsync(HomeNote);

		var saved = await rig.SendAsync(new SaveMemory("Another note"));

		Assert.Null(saved.Problem);
		Assert.Equal(updated, saved.Updated);
		Assert.Equal(updated ? 1 : 2, saved.Count);
		Assert.Equal(related, saved.Related is not null);
		if (saved.Related is { } hit)
		{
			Assert.Equal(HomeNote, hit.Text);
			Assert.Equal(1, hit.Number);
			Assert.Equal(cosine, hit.Score, 3);
		}
		Assert.Equal(updated ? new[] { "Another note" } : new[] { HomeNote, "Another note" }, await rig.TextsAsync());
		var lastEvent = rig.Events.Last();
		Assert.Equal(updated, lastEvent is MemoryUpdated);
		Assert.Equal(!updated, lastEvent is MemorySaved);
	}

	[Fact]
	public async Task A_replaced_note_takes_the_new_text_and_time_and_a_related_note_is_kept()
	{
		var vectors = new Dictionary<string, float[]>
		{
			["Old home"] = [1f, 0f, 0f],
			["New home"] = MemoryRig.Angle(0.97),
			["Close cousin"] = MemoryRig.Angle(0.7),
		};
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("Old home");

		rig.Clock.Advance(TimeSpan.FromHours(5));
		var replaced = await rig.SendAsync(new SaveMemory("New home"));
		var listed = await rig.SendAsync(new ListMemories());

		Assert.True(replaced.Updated);
		var only = Assert.Single(listed.Hits);
		Assert.Equal("New home", only.Text);
		Assert.Equal(MemoryRig.Start + TimeSpan.FromMinutes(1) + TimeSpan.FromHours(5), only.CreatedAt);
		var updated = Assert.IsType<MemoryUpdated>(rig.Events.Last());
		Assert.Equal("New home", updated.Note.Text);
		Assert.Equal(1, updated.Count);

		// A different cosine now: "Close cousin" is related to "New home" and both stay.
		var cousin = await rig.SendAsync(new SaveMemory("Close cousin"));
		Assert.False(cousin.Updated);
		Assert.Equal(2, cousin.Count);
		Assert.Equal("New home", cousin.Related!.Text);
	}

	[Fact]
	public async Task An_exact_repeat_replaces_the_old_note_even_without_an_embedder_and_moves_it_to_the_end()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync(HomeNote, CatNote);
		rig.Clock.Advance(TimeSpan.FromHours(1));

		// Line breaks and outer spaces are removed before the text is compared.
		var again = await rig.SendAsync(new SaveMemory("  I live in\nDa Lat  "));

		Assert.True(again.Updated);
		Assert.Equal(2, again.Count);
		Assert.Null(again.Related);
		var listed = await rig.SendAsync(new ListMemories());
		Assert.Equal([CatNote, HomeNote], listed.Hits.Select(h => h.Text));
		Assert.Equal(MemoryRig.Start + TimeSpan.FromMinutes(2) + TimeSpan.FromHours(1), listed.Hits[1].CreatedAt);
		var updated = Assert.IsType<MemoryUpdated>(rig.Events.Last());
		Assert.Equal((2, 2, HomeNote), (updated.Note.Number, updated.Count, updated.Note.Text)); // the replaced note is number 2 now
		Assert.Equal(1, (await rig.SendAsync(new SearchMemory("Lat"))).Hits.Single().Number - 1);
	}

	[Fact]
	public async Task An_exact_repeat_replaces_the_old_note_with_an_embedder_too()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote);

		var again = await rig.SendAsync(new SaveMemory(HomeNote));

		Assert.True(again.Updated);
		Assert.Equal(1, again.Count);
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
	}

	[Fact]
	public async Task A_blank_note_is_refused_and_nothing_is_stored()
	{
		using var rig = new MemoryRig();

		foreach (var text in new[] { "", "   ", "\r\n\t " })
		{
			var saved = await rig.SendAsync(new SaveMemory(text));
			Assert.Equal("Nothing to save.", saved.Problem);
			Assert.Equal(0, saved.Count);
		}

		Assert.Empty(await rig.TextsAsync());
		Assert.Empty(rig.Events);
		Assert.Empty(rig.Hashing.Calls);
	}

	// ---- saving without a working model ----

	[Fact]
	public async Task An_embedder_that_returns_null_still_saves_the_text_and_the_note_has_no_vector()
	{
		using var rig = new MemoryRig();
		rig.Hashing.ReturnNull = true;

		var saved = await rig.SendAsync(new SaveMemory(HomeNote));

		Assert.Null(saved.Problem);
		Assert.Equal(1, saved.Count);
		var status = await rig.StatusAsync();
		Assert.Equal((1, 1), (status.Notes, status.MissingVectors));
		Assert.Null(status.StoredModelId);
		Assert.Null(status.Dimension);
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM notes WHERE embedded = 0"));
		Assert.Equal([HomeNote], (await rig.SendAsync(new SearchMemory("Lat"))).Hits.Select(h => h.Text));
	}

	[Fact]
	public async Task An_embedder_that_throws_still_saves_the_text_and_search_still_finds_it_by_words()
	{
		using var rig = new MemoryRig();
		rig.Hashing.Throw = true;

		var first = await rig.SendAsync(new SaveMemory(HomeNote));
		var second = await rig.SendAsync(new SaveMemory(CatNote));

		Assert.Null(first.Problem);
		Assert.Null(second.Problem);
		Assert.Equal(2, second.Count);
		Assert.Equal(2, (await rig.StatusAsync()).MissingVectors);
		Assert.Equal([CatNote], (await rig.SendAsync(new SearchMemory("Mimi"))).Hits.Select(h => h.Text));
	}

	[Fact]
	public async Task Cancelling_a_save_ends_the_command_and_stores_nothing()
	{
		using var rig = new MemoryRig();
		using var cancelled = new CancellationTokenSource();
		await cancelled.CancelAsync();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.SendAsync(new SaveMemory(HomeNote), cancelled.Token));

		Assert.Empty(await rig.TextsAsync());
	}

	[Fact]
	public async Task An_embedder_that_cancels_is_not_treated_as_a_missing_model()
	{
		using var rig = new MemoryRig();
		rig.Hashing.Override = (_, _) => throw new OperationCanceledException();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.SendAsync(new SaveMemory(HomeNote)));

		Assert.Empty(await rig.TextsAsync());
	}

	// ---- writing and reading back ----

	[Fact]
	public async Task A_note_is_written_and_read_back_with_its_text_time_and_dated_line_also_after_a_restart()
	{
		using var rig = new MemoryRig();
		var saved = new[] { "Tôi sống ở Đà Lạt", "line one\r\nline two", new string('x', 1_200) };
		var expected = new[] { "Tôi sống ở Đà Lạt", "line one line two", new string('x', 1_200) };
		await rig.SaveAllAsync(saved);

		var before = await rig.SendAsync(new ListMemories());
		rig.Reopen();
		var after = await rig.SendAsync(new ListMemories());

		foreach (var listed in new[] { before, after })
		{
			Assert.Null(listed.Problem);
			Assert.Equal(expected, listed.Hits.Select(h => h.Text));
			Assert.Equal([1, 2, 3], listed.Hits.Select(h => h.Number));
			Assert.Equal(
				[MemoryRig.Start, MemoryRig.Start.AddMinutes(1), MemoryRig.Start.AddMinutes(2)],
				listed.Hits.Select(h => h.CreatedAt));
			Assert.Equal(3, listed.Total);
		}
		var local = MemoryRig.Start.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
		Assert.Equal($"- {local} · Tôi sống ở Đà Lạt", after.Hits[0].Line);
	}

	[Fact]
	public async Task The_memory_file_is_created_in_the_data_folder_on_the_first_command_and_not_before()
	{
		using var rig = new MemoryRig();
		Assert.False(Directory.Exists(rig.Folder));

		await rig.SendAsync(new ListMemories());

		Assert.True(File.Exists(rig.DatabasePath));
	}

	[Fact]
	public async Task Many_saves_at_once_all_arrive()
	{
		using var rig = new MemoryRig();
		rig.Hashing.DuplicateSimilarity = 2; // never a duplicate: hashed vectors of short texts could collide
		var texts = Enumerable.Range(1, 24).Select(i => $"parallel note number {i}").ToList();

		var results = await Task.WhenAll(texts.Select(t => rig.SendAsync(new SaveMemory(t))));

		Assert.All(results, r => Assert.Null(r.Problem));
		var listed = await rig.TextsAsync();
		Assert.Equal(texts.Order(), listed.Order());
		Assert.Equal(24, (await rig.StatusAsync()).Notes);
		Assert.Equal(24, rig.Scalar("SELECT count(*) FROM note_blob"));
	}

	// ---- failures leave nothing half written ----

	[Fact]
	public async Task A_failure_while_writing_the_vector_leaves_no_half_written_note()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote);
		rig.Exec("CREATE TRIGGER fail_vector BEFORE INSERT ON note_blob BEGIN SELECT RAISE(ABORT, 'injected vector failure'); END");

		var failed = await rig.SendAsync(new SaveMemory(CatNote));

		Assert.NotNull(failed.Problem);
		Assert.Contains("injected vector failure", failed.Problem);
		Assert.StartsWith("Memory is unavailable: ", failed.Problem);
		Assert.EndsWith("The file memory.db was left unchanged.", failed.Problem);
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM notes"));
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
		Assert.Equal([HomeNote], await rig.TextsAsync());
		Assert.DoesNotContain(rig.Events, e => e is MemorySaved { Note.Text: CatNote });

		// The fault is gone: the same save works.
		rig.Exec("DROP TRIGGER fail_vector");
		Assert.Equal(2, (await rig.SendAsync(new SaveMemory(CatNote))).Count);
	}

	[Fact]
	public async Task A_failure_while_writing_the_note_leaves_the_vectors_alone()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote);
		rig.Exec("CREATE TRIGGER fail_note BEFORE INSERT ON notes WHEN NEW.text = 'poison' BEGIN SELECT RAISE(ABORT, 'injected note failure'); END");

		var failed = await rig.SendAsync(new SaveMemory("poison"));

		Assert.Contains("injected note failure", failed.Problem);
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM notes"));
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
		Assert.Equal([HomeNote], await rig.TextsAsync());
	}

	[Fact]
	public async Task A_failure_while_replacing_a_note_keeps_the_old_note_and_its_vector()
	{
		var vectors = new Dictionary<string, float[]> { ["Old home"] = [1f, 0f, 0f], ["New home"] = MemoryRig.Angle(0.97), ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("Old home");
		rig.Exec("CREATE TRIGGER fail_vector BEFORE INSERT ON note_blob BEGIN SELECT RAISE(ABORT, 'injected vector failure'); END");

		var failed = await rig.SendAsync(new SaveMemory("New home"));

		// The old note was deleted inside the transaction before the failure: it must be back, with its vector.
		Assert.NotNull(failed.Problem);
		Assert.Equal(["Old home"], await rig.TextsAsync());
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
		Assert.Equal(["Old home"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
		Assert.Equal(0, (await rig.StatusAsync()).MissingVectors);
		Assert.DoesNotContain(rig.Events, e => e is MemoryUpdated);
	}

	// ---- a corrupt file is never overwritten ----

	[Fact]
	public async Task A_corrupt_memory_file_is_not_overwritten_and_every_command_answers_with_a_problem_text()
	{
		using var rig = new MemoryRig();
		Directory.CreateDirectory(rig.Folder);
		var junk = new byte[4_096];
		new Random(7).NextBytes(junk);
		await File.WriteAllBytesAsync(rig.DatabasePath, junk);
		var legacy = Path.Combine(rig.Folder, "memory.md");
		await File.WriteAllTextAsync(legacy, "- 2026-01-15 10:00 · an old note\n");

		MemoryResult[] answers =
		[
			await rig.SendAsync(new SaveMemory(HomeNote)),
			await rig.SendAsync(new SearchMemory("home")),
			await rig.SendAsync(new ListMemories()),
			await rig.SendAsync(new GetRecentMemories(300)),
			await rig.SendAsync(new ForgetMemory(1)),
			await rig.SendAsync(new ReindexMemory()),
			await rig.SendAsync(new ImportLegacyNotes(legacy)),
			await rig.SendAsync(new GetMemoryStatus()),
		];

		foreach (var answer in answers)
		{
			Assert.NotNull(answer.Problem);
			Assert.StartsWith("Memory is unavailable: ", answer.Problem);
			Assert.EndsWith("The file memory.db was left unchanged.", answer.Problem);
		}
		Assert.Equal(junk, await File.ReadAllBytesAsync(rig.DatabasePath));
		Assert.Equal(["memory.db", "memory.md"], Directory.GetFileSystemEntries(rig.Folder).Select(entry => Path.GetFileName(entry)).Order());
		Assert.True(File.Exists(legacy));
		Assert.Contains(rig.Events, e => e is LegacyImportFailed);
		var status = (MemoryStatus)answers[^1];
		Assert.Equal("unavailable", status.Store);
	}

	[Fact]
	public async Task A_failed_open_is_tried_again_by_the_next_command()
	{
		using var rig = new MemoryRig();
		Directory.CreateDirectory(rig.Folder);
		await File.WriteAllBytesAsync(rig.DatabasePath, new byte[2_048].Select((_, i) => (byte)(i * 31 + 7)).ToArray());
		Assert.NotNull((await rig.SendAsync(new SaveMemory(HomeNote))).Problem);

		// The user repairs the problem (here: removes the damaged file); the same hub works without a restart.
		File.Delete(rig.DatabasePath);
		var saved = await rig.SendAsync(new SaveMemory(HomeNote));

		Assert.Null(saved.Problem);
		Assert.Equal(1, saved.Count);
	}

	[Fact]
	public async Task A_data_folder_that_cannot_be_created_gives_a_problem_text_and_not_an_exception()
	{
		var blocker = Path.Combine(Path.GetTempPath(), "crewdaemon-vector-memory-blocker-" + Guid.NewGuid().ToString("N"));
		await File.WriteAllTextAsync(blocker, "a file where a folder is needed");
		try
		{
			using var hub = new MemoryHub(Path.Combine(blocker, "data"), () => null, VectorBackend.Blob, TimeProvider.System);

			var saved = await hub.SendAsync(new SaveMemory(HomeNote));
			var listed = await hub.SendAsync(new ListMemories());

			Assert.StartsWith("Memory is unavailable: ", saved.Problem);
			Assert.StartsWith("Memory is unavailable: ", listed.Problem);
		}
		finally
		{
			File.Delete(blocker);
		}
	}

	// ---- the model changes ----

	[Fact]
	public async Task A_new_model_id_re_embeds_every_note_keeps_every_text_and_writes_a_backup()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("alpha note", "bravo note", "charlie note");
		Assert.False(File.Exists(rig.BackupPath));
		rig.Hashing.ModelId = "hash-v2";

		var saved = await rig.SendAsync(new SaveMemory("delta note"));
		await rig.WaitForIndexAsync();

		Assert.Null(saved.Problem);
		Assert.True(File.Exists(rig.BackupPath));
		var status = await rig.StatusAsync();
		Assert.Equal("hash-v2", status.StoredModelId);
		Assert.Equal("hash-v2", status.EmbedderModelId);
		Assert.Equal((4, 0), (status.Notes, status.MissingVectors));
		Assert.Equal(["alpha note", "bravo note", "charlie note", "delta note"], await rig.TextsAsync());
		// The copy is the file as it was before the change: three notes, the old model.
		Assert.Equal(3, MemoryRig.ScalarOf(rig.BackupPath, "SELECT count(*) FROM notes"));
		Assert.Equal("hash-64", MemoryRig.TextOf(rig.BackupPath, "SELECT value FROM meta WHERE key = 'model_id'"));
		// The three old notes were embedded again, as passages.
		Assert.Equal(2, rig.Hashing.Calls.Count(c => c.Kind == EmbedKind.Passage && c.Text == "alpha note"));
		var reindexed = Assert.Single(rig.Events.OfType<MemoryReindexed>());
		Assert.Equal((3, 0), (reindexed.Embedded, reindexed.Missing));
	}

	[Fact]
	public async Task A_new_vector_length_re_embeds_every_note_and_keeps_every_text()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("alpha note", "bravo note");
		Assert.Equal(64, (await rig.StatusAsync()).Dimension);
		rig.Hashing.Dimensions = 16; // same model id, other length: the old vectors cannot be compared

		var saved = await rig.SendAsync(new SaveMemory("charlie note"));
		await rig.WaitForIndexAsync();

		Assert.Null(saved.Problem);
		Assert.True(File.Exists(rig.BackupPath));
		var status = await rig.StatusAsync();
		Assert.Equal(16, status.Dimension);
		Assert.Equal((3, 0), (status.Notes, status.MissingVectors));
		Assert.Equal(["alpha note", "bravo note", "charlie note"], await rig.TextsAsync());
	}

	[Fact]
	public async Task Vectors_of_another_model_are_never_compared_so_a_search_before_the_rebuild_uses_words_only()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note");
		Assert.Equal(["home note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
		rig.Hashing.ModelId = "another-model";

		var found = await rig.SendAsync(new SearchMemory("dwelling"));

		Assert.Empty(found.Hits);
		Assert.False(File.Exists(rig.BackupPath)); // a search never rebuilds
		var status = await rig.StatusAsync();
		Assert.Equal("hash-64", status.StoredModelId);
		Assert.Equal("another-model", status.EmbedderModelId);
	}

	[Fact]
	public async Task The_rebuild_command_also_follows_a_model_change()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note", "tea note");
		rig.Hashing.ModelId = "another-model";

		var rebuilt = await rig.SendAsync(new ReindexMemory());

		Assert.Equal(2, rebuilt.Embedded);
		Assert.True(File.Exists(rig.BackupPath));
		var status = await rig.StatusAsync();
		Assert.Equal(("another-model", 0), (status.StoredModelId, status.MissingVectors));
		Assert.Equal(["home note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
	}

	// ---- rebuilding vectors ----

	[Fact]
	public async Task Reindex_gives_a_vector_to_every_note_that_was_saved_while_the_model_was_missing()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync("home note", "tea note");
		Assert.Equal(2, (await rig.StatusAsync()).MissingVectors);
		Assert.Empty((await rig.SendAsync(new SearchMemory("dwelling"))).Hits);

		rig.Hashing.ReturnNull = false;
		var rebuilt = await rig.SendAsync(new ReindexMemory());

		Assert.Null(rebuilt.Problem);
		Assert.Equal(2, rebuilt.Embedded);
		var status = await rig.StatusAsync();
		Assert.Equal((0, "hash-64", 3), (status.MissingVectors, status.StoredModelId, status.Dimension));
		Assert.Equal(["home note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
		Assert.Equal(["home note", "tea note"], await rig.TextsAsync());
	}

	[Fact]
	public async Task Reindex_publishes_progress_for_each_batch_of_sixteen_and_one_final_event()
	{
		using var rig = new MemoryRig();
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync([.. Enumerable.Range(1, 20).Select(i => $"note about topic {i}")]);
		rig.Hashing.ReturnNull = false;

		var rebuilt = await rig.SendAsync(new ReindexMemory());

		Assert.Equal(20, rebuilt.Embedded);
		var progress = rig.Events.OfType<MemoryReindexProgress>().Select(p => (p.Done, p.Total)).ToList();
		Assert.Equal(new[] { (16, 20), (20, 20) }, progress);
		var finished = Assert.Single(rig.Events.OfType<MemoryReindexed>());
		Assert.Equal((20, 0), (finished.Embedded, finished.Missing));
		Assert.IsType<MemoryReindexed>(rig.Events.Last());
	}

	[Fact]
	public async Task Reindex_without_an_embedder_or_with_a_model_that_is_not_ready_does_nothing_and_loses_nothing()
	{
		using var rig = new MemoryRig();
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync(HomeNote, CatNote);

		var notReady = await rig.SendAsync(new ReindexMemory());
		rig.Embedder = null;
		var noEmbedder = await rig.SendAsync(new ReindexMemory());

		Assert.Null(notReady.Problem);
		Assert.Equal(0, notReady.Embedded);
		Assert.Null(noEmbedder.Problem);
		Assert.Equal(0, noEmbedder.Embedded);
		var status = await rig.StatusAsync();
		Assert.Equal((2, 2), (status.Notes, status.MissingVectors));
		Assert.Null(status.EmbedderModelId);
		Assert.Equal([HomeNote, CatNote], await rig.TextsAsync());
		Assert.False((await rig.StatusAsync()).Reindexing);
	}

	[Fact]
	public async Task Only_one_rebuild_runs_at_a_time_and_a_second_request_returns_zero()
	{
		using var rig = new MemoryRig();
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync("alpha note", "bravo note", "charlie note");
		var gate = new GateEmbedder();
		rig.Embedder = gate;

		var first = rig.SendAsync(new ReindexMemory());
		await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));
		var second = await rig.SendAsync(new ReindexMemory());
		var whileRunning = await rig.StatusAsync();
		gate.Release();
		var finished = await first.WaitAsync(TimeSpan.FromSeconds(10));

		Assert.Equal(0, second.Embedded);
		Assert.True(whileRunning.Reindexing);
		Assert.Equal(3, finished.Embedded);
		var status = await rig.StatusAsync();
		Assert.Equal((0, false), (status.MissingVectors, status.Reindexing));
	}

	[Fact]
	public async Task Disposing_the_hub_stops_a_rebuild_that_is_running()
	{
		using var rig = new MemoryRig();
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync("alpha note", "bravo note");
		var gate = new GateEmbedder();
		rig.Embedder = gate;
		var running = rig.SendAsync(new ReindexMemory());
		await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));

		rig.Hub.Dispose();
		var ended = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(10)));

		Assert.True(ended is OperationCanceledException or ObjectDisposedException, $"The rebuild should stop, but it ended with: {ended?.GetType().Name ?? "no exception"}");
	}

	// ---- forgetting ----

	[Fact]
	public async Task Forget_removes_the_nth_note_and_the_numbers_close_up()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("note A", "note B", "note C");

		var forgotten = await rig.SendAsync(new ForgetMemory(2));

		Assert.True(forgotten.Forgotten);
		Assert.Equal(2, forgotten.Count);
		var listed = await rig.SendAsync(new ListMemories());
		Assert.Equal(["note A", "note C"], listed.Hits.Select(h => h.Text));
		Assert.Equal([1, 2], listed.Hits.Select(h => h.Number));
		var published = Assert.IsType<MemoryForgotten>(rig.Events.Last());
		Assert.Equal((2, 2), (published.Number, published.Count));

		// The note that was number 3 is number 2 now.
		Assert.True((await rig.SendAsync(new ForgetMemory(2))).Forgotten);
		Assert.Equal(["note A"], await rig.TextsAsync());
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-1)]
	[InlineData(4)]
	[InlineData(int.MaxValue)]
	public async Task Forget_with_a_number_that_does_not_exist_changes_nothing(int number)
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("note A", "note B", "note C");
		var eventsBefore = rig.Events.Count;

		var forgotten = await rig.SendAsync(new ForgetMemory(number));

		Assert.False(forgotten.Forgotten);
		Assert.Null(forgotten.Problem);
		Assert.Equal(3, forgotten.Count);
		Assert.Equal(["note A", "note B", "note C"], await rig.TextsAsync());
		Assert.Equal(eventsBefore, rig.Events.Count);
	}

	[Fact]
	public async Task Forget_on_an_empty_memory_is_not_an_error()
	{
		using var rig = new MemoryRig();

		var forgotten = await rig.SendAsync(new ForgetMemory(1));

		Assert.False(forgotten.Forgotten);
		Assert.Equal(0, forgotten.Count);
		Assert.Null(forgotten.Problem);
	}

	[Fact]
	public async Task A_forgotten_note_is_no_longer_found_by_meaning_and_its_vector_is_gone()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note", "tea note");
		Assert.Equal(["home note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));

		await rig.SendAsync(new ForgetMemory(1));

		Assert.Empty((await rig.SendAsync(new SearchMemory("dwelling"))).Hits);
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
	}

	// ---- the notes for the system prompt ----

	[Fact]
	public async Task Recent_notes_are_the_newest_that_fit_the_budget_and_come_back_oldest_first()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		var notes = Enumerable.Range(1, 5).Select(i => i.ToString(CultureInfo.InvariantCulture).PadRight(100, 'x')).ToArray();
		await rig.SaveAllAsync(notes);

		Assert.Equal(notes[2..], (await rig.SendAsync(new GetRecentMemories(300))).Texts);   // 3 x 100 = 300 fits exactly
		Assert.Equal(notes[3..], (await rig.SendAsync(new GetRecentMemories(299))).Texts);
		Assert.Empty((await rig.SendAsync(new GetRecentMemories(99))).Texts);
		Assert.Equal(notes, (await rig.SendAsync(new GetRecentMemories(10_000))).Texts);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-5)]
	public async Task Recent_notes_with_no_budget_are_empty(int budget)
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync(HomeNote);

		var recent = await rig.SendAsync(new GetRecentMemories(budget));

		Assert.Null(recent.Problem);
		Assert.Empty(recent.Texts);
	}

	[Fact]
	public async Task A_recent_note_longer_than_two_hundred_characters_is_cut_and_ends_with_an_ellipsis()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync("short note", new string('z', 250), new string('y', 200));
		var cut = new string('z', 200) + "…";

		var all = await rig.SendAsync(new GetRecentMemories(10_000));
		Assert.Equal(["short note", cut, new string('y', 200)], all.Texts);
		Assert.Equal(201, all.Texts[1].Length);

		// The cut note counts with its cut length (201), not 250: newest first the sums are 200, 401 and 411.
		Assert.Equal([cut, new string('y', 200)], (await rig.SendAsync(new GetRecentMemories(401))).Texts);
		Assert.Equal([new string('y', 200)], (await rig.SendAsync(new GetRecentMemories(400))).Texts);
		Assert.Empty((await rig.SendAsync(new GetRecentMemories(199))).Texts);
	}

	[Fact]
	public async Task When_the_newest_note_does_not_fit_no_older_note_is_used_in_its_place()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync("short", new string('q', 150));

		// The newest (150) does not fit in 100; the older, shorter note is not skipped to: the list stops at the first that does not fit.
		Assert.Empty((await rig.SendAsync(new GetRecentMemories(100))).Texts);
	}

	// ---- events ----

	[Fact]
	public async Task A_listener_that_throws_does_not_fail_the_command_or_stop_the_other_listeners()
	{
		using var rig = new MemoryRig();
		var heard = new List<IMemoryEvent>();
		rig.Hub.Published += _ => throw new InvalidOperationException("a broken listener");
		rig.Hub.Published += e =>
		{
			lock (heard)
				heard.Add(e);
		};

		var saved = await rig.SendAsync(new SaveMemory(HomeNote));
		var forgotten = await rig.SendAsync(new ForgetMemory(1));

		Assert.Null(saved.Problem);
		Assert.Equal(1, saved.Count);
		Assert.True(forgotten.Forgotten);
		lock (heard)
			Assert.Equal(["MemorySaved", "MemoryForgotten"], heard.Select(e => e.GetType().Name));
	}

	[Fact]
	public async Task Events_come_after_the_commit_and_outside_the_lock_so_a_listener_can_read_the_notes()
	{
		using var rig = new MemoryRig();
		int? seenByListener = null;
		rig.Hub.Published += e =>
		{
			if (e is not MemorySaved)
				return;
			// If the event were raised before the commit, or while the lock is held, this read would see nothing or wait for ever.
			var read = rig.Hub.SendAsync(new ListMemories());
			if (read.Wait(TimeSpan.FromSeconds(10)))
				seenByListener = read.Result.Total;
		};

		await rig.SendAsync(new SaveMemory(HomeNote));

		Assert.Equal(1, seenByListener);
	}

	[Fact]
	public async Task A_new_note_is_announced_with_the_note_and_the_new_count()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote, CatNote);

		var saved = rig.Events.OfType<MemorySaved>().ToList();

		Assert.Equal([HomeNote, CatNote], saved.Select(e => e.Note.Text));
		Assert.Equal([1, 2], saved.Select(e => e.Count));
		Assert.Equal([1, 2], saved.Select(e => e.Note.Number));
	}

	[Fact]
	public async Task Reading_commands_publish_no_events()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote);
		var before = rig.Events.Count;

		await rig.SendAsync(new SearchMemory("Lat"));
		await rig.SendAsync(new ListMemories());
		await rig.SendAsync(new GetRecentMemories(100));
		await rig.SendAsync(new GetMemoryStatus());

		Assert.Equal(before, rig.Events.Count);
	}

	// ---- order and status ----

	[Fact]
	public async Task Notes_saved_in_the_same_second_keep_the_order_they_were_saved_in()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		foreach (var text in new[] { "first", "second", "third" })
			await rig.SendAsync(new SaveMemory(text)); // the clock is not advanced

		var listed = await rig.SendAsync(new ListMemories());

		Assert.Equal(["first", "second", "third"], listed.Hits.Select(h => h.Text));
		Assert.Equal([1, 2, 3], listed.Hits.Select(h => h.Number));
		Assert.Single(listed.Hits.Select(h => h.CreatedAt).Distinct());

		// Forgetting by number follows the same order, and a repeat of the first goes to the end even in the same second.
		await rig.SendAsync(new SaveMemory("first"));
		Assert.Equal(["second", "third", "first"], await rig.TextsAsync());
		await rig.SendAsync(new ForgetMemory(2));
		Assert.Equal(["second", "first"], await rig.TextsAsync());
	}

	[Fact]
	public async Task The_status_reports_notes_models_dimension_missing_vectors_and_the_store()
	{
		using var rig = new MemoryRig();

		var empty = await rig.StatusAsync();
		Assert.Equal((0, null, "hash-64", null, 0, "blob", false), (empty.Notes, empty.StoredModelId, empty.EmbedderModelId, empty.Dimension, empty.MissingVectors, empty.Store, empty.Reindexing));

		await rig.SaveAllAsync(HomeNote);
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync(CatNote);
		var filled = await rig.StatusAsync();
		Assert.Equal((2, "hash-64", "hash-64", 64, 1, "blob", false), (filled.Notes, filled.StoredModelId, filled.EmbedderModelId, filled.Dimension, filled.MissingVectors, filled.Store, filled.Reindexing));

		rig.Embedder = null;
		Assert.Null((await rig.StatusAsync()).EmbedderModelId);
	}

	// ---- the hub itself ----

	[Fact]
	public async Task A_disposed_hub_refuses_commands_with_an_object_disposed_exception()
	{
		var rig = new MemoryRig();
		await rig.SaveAllAsync(HomeNote);
		rig.Hub.Dispose();
		try
		{
			await Assert.ThrowsAsync<ObjectDisposedException>(() => rig.SendAsync(new ListMemories()));
			rig.Hub.Dispose(); // a second dispose is harmless
		}
		finally
		{
			rig.Dispose();
		}
	}

	[Fact]
	public void Creating_a_hub_does_no_work_and_never_throws()
	{
		var folder = Path.Combine(Path.GetTempPath(), "crewdaemon-vector-memory-test-" + Guid.NewGuid().ToString("N"));

		using var hub = new MemoryHub(folder, () => throw new InvalidOperationException("the embedder must not be asked yet"));

		Assert.False(Directory.Exists(folder));
	}

	[Fact]
	public async Task Notes_survive_when_the_hub_is_replaced_by_a_new_one_on_the_same_folder()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note");

		rig.Reopen();

		Assert.Equal(["home note"], await rig.TextsAsync());
		Assert.Equal(["home note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
		Assert.Equal(0, (await rig.StatusAsync()).MissingVectors);
	}

	// ---- more about the model and the vectors ----

	[Fact]
	public async Task A_model_change_on_an_empty_memory_writes_no_backup_and_starts_no_rebuild()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("first note");
		await rig.SendAsync(new ForgetMemory(1));
		rig.Hashing.ModelId = "hash-v2";

		await rig.SaveAllAsync("second note");

		Assert.False(File.Exists(rig.BackupPath)); // nothing to lose, so nothing to copy
		var status = await rig.StatusAsync();
		Assert.Equal(("hash-v2", 0), (status.StoredModelId, status.MissingVectors));
		Assert.Empty(rig.Events.OfType<MemoryReindexed>());
	}

	[Fact]
	public async Task Each_model_change_makes_a_fresh_copy_of_the_file_as_it_was_before_that_change()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("alpha note", "bravo note");
		rig.Hashing.ModelId = "hash-v2";
		await rig.SendAsync(new SaveMemory("charlie note"));
		await rig.WaitForIndexAsync();
		Assert.Equal(2, MemoryRig.ScalarOf(rig.BackupPath, "SELECT count(*) FROM notes"));
		Assert.Equal("hash-64", MemoryRig.TextOf(rig.BackupPath, "SELECT value FROM meta WHERE key = 'model_id'"));

		rig.Hashing.ModelId = "hash-v3";
		await rig.SendAsync(new SaveMemory("delta note"));
		await rig.WaitForIndexAsync();

		Assert.Equal(3, MemoryRig.ScalarOf(rig.BackupPath, "SELECT count(*) FROM notes"));
		Assert.Equal("hash-v2", MemoryRig.TextOf(rig.BackupPath, "SELECT value FROM meta WHERE key = 'model_id'"));
		Assert.Equal(["alpha note", "bravo note", "charlie note", "delta note"], await rig.TextsAsync());
	}

	[Fact]
	public async Task A_save_while_the_model_is_missing_does_not_touch_the_stored_model_and_makes_no_backup()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("alpha note");
		rig.Hashing.ModelId = "hash-v2";
		rig.Hashing.ReturnNull = true; // the new model is not ready yet

		var saved = await rig.SendAsync(new SaveMemory("bravo note"));

		Assert.Null(saved.Problem);
		Assert.False(File.Exists(rig.BackupPath));
		var status = await rig.StatusAsync();
		Assert.Equal(("hash-64", 1), (status.StoredModelId, status.MissingVectors));
		Assert.Equal(["alpha note", "bravo note"], await rig.TextsAsync());
	}

	[Fact]
	public async Task A_search_with_vectors_of_another_length_under_the_same_model_id_uses_words_only()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note");
		rig.Hashing.Override = (text, _) => text == "dwelling" ? [1f, 0f, 0f, 0f] : null; // four numbers now, the same model id

		var found = await rig.SendAsync(new SearchMemory("dwelling"));

		Assert.Null(found.Problem);
		Assert.Empty(found.Hits);
	}

	[Fact]
	public async Task An_embedder_that_returns_an_empty_vector_is_treated_as_a_missing_model()
	{
		using var rig = new MemoryRig();
		rig.Hashing.Override = (_, _) => [];

		var saved = await rig.SendAsync(new SaveMemory(HomeNote));

		Assert.Null(saved.Problem);
		Assert.Equal(1, (await rig.StatusAsync()).MissingVectors);
		Assert.Null((await rig.StatusAsync()).Dimension);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-3)]
	public async Task A_limit_below_one_still_returns_the_best_match_by_meaning(int limit)
	{
		var vectors = new Dictionary<string, float[]> { ["weak"] = MemoryRig.Angle(0.6), ["strong"] = MemoryRig.Angle(0.96), ["compass heading"] = MemoryRig.Angle(1.0) };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors, duplicate: 0.999) };
		await rig.SaveAllAsync("weak", "strong");

		var found = await rig.SendAsync(new SearchMemory("compass heading", limit));

		Assert.Equal(["strong"], found.Hits.Select(h => h.Text));
	}

	[Fact]
	public async Task Keyword_matches_are_not_cut_by_the_limit()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync("tea one", "tea two", "tea three", "coffee");

		var found = await rig.SendAsync(new SearchMemory("tea", Limit: 1));

		Assert.Equal(["tea one", "tea two", "tea three"], found.Hits.Select(h => h.Text));
	}

	[Fact]
	public async Task When_the_embedder_is_gone_notes_with_vectors_are_still_found_by_words_forgotten_and_replaced_cleanly()
	{
		using var rig = new MemoryRig();
		await rig.SaveAllAsync("alpha note", "bravo note", "charlie note");
		Assert.Equal(3, rig.Scalar("SELECT count(*) FROM note_blob"));
		rig.Embedder = null;

		Assert.Equal(["bravo note"], (await rig.SendAsync(new SearchMemory("bravo"))).Hits.Select(h => h.Text));
		Assert.True((await rig.SendAsync(new ForgetMemory(1))).Forgotten);
		Assert.Equal(2, rig.Scalar("SELECT count(*) FROM note_blob"));

		// An exact repeat removes the old vector and the new note has none until a model comes back.
		var repeated = await rig.SendAsync(new SaveMemory("bravo note"));
		Assert.True(repeated.Updated);
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
		Assert.Equal(1, (await rig.StatusAsync()).MissingVectors);
		Assert.Equal(["charlie note", "bravo note"], await rig.TextsAsync());
	}

	[Fact]
	public async Task A_note_forgotten_during_a_rebuild_gets_no_vector_and_the_others_still_do()
	{
		using var rig = new MemoryRig();
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync("alpha note", "bravo note");
		var gate = new GateEmbedder();
		rig.Embedder = gate;

		var rebuilding = rig.SendAsync(new ReindexMemory());
		await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10)); // waiting inside the embedding of the first note
		Assert.True((await rig.SendAsync(new ForgetMemory(1))).Forgotten);
		gate.Release();
		var rebuilt = await rebuilding.WaitAsync(TimeSpan.FromSeconds(10));

		Assert.Equal(1, rebuilt.Embedded); // only "bravo note"
		Assert.Equal(["bravo note"], await rig.TextsAsync());
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
		var status = await rig.StatusAsync();
		Assert.Equal((1, 0), (status.Notes, status.MissingVectors));
	}

	[Fact]
	public async Task A_new_note_that_takes_the_place_of_one_forgotten_during_a_rebuild_keeps_its_own_vector()
	{
		// Ids are reused when the newest note goes, so the new note gets the id of the one the rebuild is working on.
		using var rig = new MemoryRig();
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync("home note");
		var gate = new GateEmbedder
		{
			Vector = text => text is "tea note" or "tea question" ? [0f, 1f, 0f] : [1f, 0f, 0f],
		};
		rig.Embedder = gate;

		var rebuilding = rig.SendAsync(new ReindexMemory());
		await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10)); // the rebuild holds the vector of "home note"
		Assert.True((await rig.SendAsync(new ForgetMemory(1))).Forgotten);
		var saving = rig.SendAsync(new SaveMemory("tea note")); // waits at the same gate
		gate.Release();
		await Task.WhenAll(rebuilding, saving).WaitAsync(TimeSpan.FromSeconds(10));
		await rig.WaitForIndexAsync();

		// One note, and its vector is the one made for its own text, not the one made for the forgotten text.
		Assert.Equal(["tea note"], await rig.TextsAsync());
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
		Assert.Equal(["tea note"], (await rig.SendAsync(new SearchMemory("tea question"))).Hits.Select(h => h.Text));
		Assert.Empty((await rig.SendAsync(new SearchMemory("home question"))).Hits);
	}

	[Fact]
	public async Task Two_hubs_on_the_same_folder_see_each_others_notes()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		using var other = new MemoryHub(rig.Folder, () => null, VectorBackend.Blob, rig.Clock);

		await rig.SendAsync(new SaveMemory("saved by the first"));
		await other.SendAsync(new SaveMemory("saved by the second"));
		var seenByFirst = await rig.TextsAsync();
		var seenBySecond = (await other.SendAsync(new ListMemories())).Hits.Select(h => h.Text);

		Assert.Equal(["saved by the first", "saved by the second"], seenByFirst);
		Assert.Equal(seenByFirst, seenBySecond);
		Assert.Equal(1, (await other.SendAsync(new ForgetMemory(1))).Count);
		Assert.Equal(["saved by the second"], await rig.TextsAsync());
	}

	// ---- fix round 1, B1: an all-zero vector is no vector ----

	[Fact]
	public async Task An_all_zero_vector_is_treated_as_no_vector_the_note_is_saved_found_by_words_and_retried_by_the_rebuild()
	{
		var vectors = new Dictionary<string, float[]> { ["empty note"] = [0f, 0f, 0f], ["real note"] = [1f, 0f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };

		var empty = await rig.SendAsync(new SaveMemory("empty note"));
		var real = await rig.SendAsync(new SaveMemory("real note"));

		Assert.Null(empty.Problem);
		Assert.Null(real.Problem);
		Assert.False(real.Updated);
		Assert.Null(real.Related);
		Assert.Equal(2, real.Count);
		var status = await rig.StatusAsync();
		Assert.Equal((2, 1), (status.Notes, status.MissingVectors)); // the zero vector was not stored: the note waits for a rebuild
		Assert.Equal(1, rig.Scalar("SELECT count(*) FROM note_blob"));
		Assert.Equal(["empty note"], (await rig.SendAsync(new SearchMemory("empty"))).Hits.Select(h => h.Text));
		Assert.Equal(["real note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));

		// A rebuild asks again; the model still gives zeros, so nothing changes and nothing breaks. Then the model gives a real vector.
		Assert.Equal(0, (await rig.SendAsync(new ReindexMemory())).Embedded);
		Assert.Equal(1, (await rig.StatusAsync()).MissingVectors);
		rig.Hashing.Override = (text, _) => text == "empty note" ? [0f, 1f, 0f] : text == "real note" || text == "dwelling" ? [1f, 0f, 0f] : [0f, 0f, 1f];
		Assert.Equal(1, (await rig.SendAsync(new ReindexMemory())).Embedded);
		Assert.Equal(0, (await rig.StatusAsync()).MissingVectors);
	}

	[Fact]
	public async Task A_question_whose_vector_is_all_zeros_adds_no_matches_by_meaning_and_does_not_fail()
	{
		var vectors = new Dictionary<string, float[]> { ["real note"] = [1f, 0f, 0f], ["zero question"] = [0f, 0f, 0f] };
		using var rig = new MemoryRig { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("real note");

		var found = await rig.SendAsync(new SearchMemory("zero question"));

		Assert.Null(found.Problem);
		Assert.Empty(found.Hits);
		Assert.Equal(1, found.Total);
	}
}
