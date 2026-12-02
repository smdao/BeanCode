using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeanCode.Tests;

/// <summary>A fact that runs only where the sqlite-vec library loads. Elsewhere it shows as skipped, and the blob store suite still runs.</summary>
public sealed class SqliteVecFactAttribute : FactAttribute
{
	public SqliteVecFactAttribute()
	{
		if (!VectorStoreFactory.IsSqliteVecAvailable())
			Skip = "The sqlite-vec library does not load on this machine; the blob store tests cover the same behavior.";
	}
}

/// <summary>A theory that runs only where the sqlite-vec library loads.</summary>
public sealed class SqliteVecTheoryAttribute : TheoryAttribute
{
	public SqliteVecTheoryAttribute()
	{
		if (!VectorStoreFactory.IsSqliteVecAvailable())
			Skip = "The sqlite-vec library does not load on this machine; the blob store tests cover the same behavior.";
	}
}

/// <summary>What only the sqlite-vec store does: the vec0 table, its dimension, and that it ranks like the managed store.</summary>
public class SqliteVecStoreTests
{
	static readonly string[] SampleNotes =
	[
		"green tea in the morning",
		"black tea with milk and sugar",
		"my cat sleeps on the sofa all day",
		"da lat is cold in the winter",
		"I work as a software engineer",
		"my sister lives in hanoi",
		"the favorite color of my sister is blue",
		"coffee without sugar please",
		"I walk to work every morning",
	];

	static readonly string[] SampleQueries =
	[
		"what tea do I drink",
		"where does my sister live",
		"sugar",
		"cat on the sofa",
		"winter in da lat",
		"xyz morning work walk",
		"nothing here matches qqq",
	];

	/// <summary>Opens the memory file with the sqlite-vec library loaded, so the test can look into the vec0 table.</summary>
	static SqliteConnection OpenWithVec(MemoryRig rig)
	{
		var connection = rig.OpenSecond();
		connection.EnableExtensions(true);
		try
		{
			connection.LoadExtension("vec0");
		}
		catch (SqliteException)
		{
			var file = "vec0" + (OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so");
			connection.LoadExtension(Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", file));
		}
		return connection;
	}

	static long CountVectors(MemoryRig rig)
	{
		using var connection = OpenWithVec(rig);
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT count(*) FROM note_vec";
		return (long)command.ExecuteScalar()!;
	}

	static List<long> VectorIds(MemoryRig rig)
	{
		using var connection = OpenWithVec(rig);
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT rowid FROM note_vec ORDER BY rowid";
		using var reader = command.ExecuteReader();
		var ids = new List<long>();
		while (reader.Read())
			ids.Add(reader.GetInt64(0));
		return ids;
	}

	static List<long> NoteIds(MemoryRig rig)
	{
		using var connection = rig.OpenSecond();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT id FROM notes ORDER BY id";
		using var reader = command.ExecuteReader();
		var ids = new List<long>();
		while (reader.Read())
			ids.Add(reader.GetInt64(0));
		return ids;
	}

	static string TableSql(MemoryRig rig, string table) =>
		MemoryRig.TextOf(rig.DatabasePath, $"SELECT sql FROM sqlite_master WHERE name = '{table}'");

	// ---- the store and its table ----

	[SqliteVecTheory]
	[InlineData(64)]
	[InlineData(3)]
	[InlineData(384)]
	public async Task The_vec0_table_is_made_for_the_dimension_of_the_embedder(int dimensions)
	{
		using var rig = new MemoryRig(VectorBackend.SqliteVec);
		rig.Hashing.Dimensions = dimensions;

		await rig.SaveAllAsync("a note about tea");

		var status = await rig.StatusAsync();
		Assert.Equal("sqlite-vec", status.Store);
		Assert.Equal(dimensions, status.Dimension);
		var sql = TableSql(rig, "note_vec");
		Assert.Contains("vec0", sql);
		Assert.Contains($"float[{dimensions}]", sql);
		Assert.Contains("distance_metric=cosine", sql);
		Assert.Equal(1, CountVectors(rig));
	}

	[SqliteVecFact]
	public async Task The_automatic_choice_uses_sqlite_vec_where_the_library_loads()
	{
		using var rig = new MemoryRig(VectorBackend.Auto);

		Assert.Equal("sqlite-vec", (await rig.StatusAsync()).Store);
		await rig.SaveAllAsync("a note about tea");

		Assert.Equal("sqlite-vec", (await rig.StatusAsync()).Store);
		Assert.Equal(1, CountVectors(rig));
	}

	// ---- parity with the managed store ----

	[SqliteVecFact]
	public async Task Both_stores_make_the_same_save_decisions_and_rank_the_same_way()
	{
		var blob = await RunSampleAsync(VectorBackend.Blob);
		var vec = await RunSampleAsync(VectorBackend.SqliteVec);

		Assert.Equal(blob.Saves, vec.Saves);
		Assert.Equal(blob.Searches.Count, vec.Searches.Count);
		for (var i = 0; i < blob.Searches.Count; i++)
		{
			var expected = blob.Searches[i];
			var actual = vec.Searches[i];
			Assert.Equal(expected.Select(h => (h.Number, h.Text)), actual.Select(h => (h.Number, h.Text)));
			for (var j = 0; j < expected.Count; j++)
				Assert.Equal(expected[j].Score, actual[j].Score, 4);
		}
		// The sample really did exercise meaning: some query got a hit that has a score.
		Assert.Contains(blob.Searches.SelectMany(s => s), h => h.Score > 0);
	}

	static async Task<(List<string> Saves, List<IReadOnlyList<MemoryHit>> Searches)> RunSampleAsync(VectorBackend backend)
	{
		// 0.23 is not the cosine of any two word sets here (those are k / sqrt(n * m)), so the float32 distance of vec0 and the double cosine of
		// the managed store cannot disagree about a hit that sits exactly on the minimum.
		using var rig = new MemoryRig(backend) { Embedder = new HashingEmbedder { MinSimilarity = 0.23, DuplicateSimilarity = 0.95 } };
		var saves = new List<string>();
		foreach (var note in SampleNotes.Append("Green TEA in the morning").Append("green tea in the evening"))
		{
			var saved = await rig.SendAsync(new SaveMemory(note));
			Assert.Null(saved.Problem);
			saves.Add($"{saved.Count}|{saved.Updated}|{saved.Related?.Number}|{saved.Related?.Text}");
			rig.Clock.Advance(TimeSpan.FromMinutes(1));
		}
		var searches = new List<IReadOnlyList<MemoryHit>>();
		foreach (var query in SampleQueries)
		{
			searches.Add((await rig.SendAsync(new SearchMemory(query, 3))).Hits);
			searches.Add((await rig.SendAsync(new SearchMemory(query))).Hits);
		}
		return (saves, searches);
	}

	// ---- the vector row follows the note ----

	[SqliteVecFact]
	public async Task Replacing_and_forgetting_a_note_remove_its_vector_row()
	{
		var vectors = new Dictionary<string, float[]>
		{
			["tea note"] = [1f, 0f, 0f],
			["cat note"] = [0f, 1f, 0f],
			["home note"] = [0f, 0f, 1f],
			["tea note, restated"] = MemoryRig.Angle(0.98),
		};
		using var rig = new MemoryRig(VectorBackend.SqliteVec) { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("tea note", "cat note", "home note");
		Assert.Equal(3, CountVectors(rig));

		// The same text again: the old note and its vector are replaced, not added to.
		await rig.SendAsync(new SaveMemory("cat note"));
		Assert.Equal(3, CountVectors(rig));
		Assert.Equal(NoteIds(rig), VectorIds(rig));

		// The same fact in other words: replaced as well.
		var restated = await rig.SendAsync(new SaveMemory("tea note, restated"));
		Assert.True(restated.Updated);
		Assert.Equal(3, CountVectors(rig));
		Assert.Equal(NoteIds(rig), VectorIds(rig));

		var forgotten = await rig.SendAsync(new ForgetMemory(1));
		Assert.True(forgotten.Forgotten);
		Assert.Equal(2, CountVectors(rig));
		Assert.Equal(NoteIds(rig), VectorIds(rig));
	}

	[SqliteVecFact]
	public async Task A_forgotten_note_is_not_found_by_meaning_any_more()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig(VectorBackend.SqliteVec) { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note", "tea note");
		Assert.Equal(["home note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));

		await rig.SendAsync(new ForgetMemory(1));

		Assert.Empty((await rig.SendAsync(new SearchMemory("dwelling"))).Hits);
	}

	// ---- changing the model ----

	[SqliteVecFact]
	public async Task A_new_vector_length_drops_and_recreates_the_vec0_table_and_fills_it_again()
	{
		using var rig = new MemoryRig(VectorBackend.SqliteVec);
		await rig.SaveAllAsync("alpha note", "bravo note");
		Assert.Contains("float[64]", TableSql(rig, "note_vec"));
		rig.Hashing.Dimensions = 16;

		var saved = await rig.SendAsync(new SaveMemory("charlie note"));
		await rig.WaitForIndexAsync();

		Assert.Null(saved.Problem);
		Assert.True(File.Exists(rig.BackupPath));
		Assert.Contains("float[16]", TableSql(rig, "note_vec"));
		Assert.DoesNotContain("float[64]", TableSql(rig, "note_vec"));
		Assert.Equal(3, CountVectors(rig));
		Assert.Equal(NoteIds(rig), VectorIds(rig));
		var status = await rig.StatusAsync();
		Assert.Equal((16, 0, "sqlite-vec"), (status.Dimension, status.MissingVectors, status.Store));
		Assert.Equal(["alpha note", "bravo note", "charlie note"], await rig.TextsAsync());
	}

	[SqliteVecFact]
	public async Task A_new_model_id_with_the_same_length_rebuilds_the_vectors_in_a_fresh_table()
	{
		var first = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig(VectorBackend.SqliteVec) { Embedder = MemoryRig.Mapped(first) };
		await rig.SaveAllAsync("home note", "tea note");

		// The new model puts "tea note" where "home note" was: only a real rebuild gives a search the new answer.
		rig.Embedder = new HashingEmbedder
		{
			ModelId = "second-model",
			Override = (text, _) => text switch
			{
				"tea note" => [1f, 0f, 0f],
				"dwelling" => [1f, 0f, 0f],
				_ => [0f, 1f, 0f],
			},
		};
		var rebuilt = await rig.SendAsync(new ReindexMemory());

		Assert.Equal(2, rebuilt.Embedded);
		Assert.True(File.Exists(rig.BackupPath));
		Assert.Equal(["tea note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
		Assert.Equal(2, CountVectors(rig));
	}

	// ---- nothing half written ----

	[SqliteVecFact]
	public async Task A_failure_while_replacing_a_note_gives_back_the_old_note_and_its_vec0_row()
	{
		var vectors = new Dictionary<string, float[]> { ["Old home"] = [1f, 0f, 0f], ["New home"] = MemoryRig.Angle(0.97), ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig(VectorBackend.SqliteVec) { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("Old home");
		rig.Exec("CREATE TRIGGER fail_note BEFORE INSERT ON notes WHEN NEW.text = 'New home' BEGIN SELECT RAISE(ABORT, 'injected note failure'); END");

		var failed = await rig.SendAsync(new SaveMemory("New home"));

		// The old note and its vector row were deleted inside the transaction before the failure; both must be back.
		Assert.Contains("injected note failure", failed.Problem);
		Assert.Equal(["Old home"], await rig.TextsAsync());
		Assert.Equal(1, CountVectors(rig));
		Assert.Equal(NoteIds(rig), VectorIds(rig));
		Assert.Equal(["Old home"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
		Assert.DoesNotContain(rig.Events, e => e is MemoryUpdated);
	}

	// ---- one file, two stores ----

	[SqliteVecFact]
	public async Task A_file_made_with_the_blob_store_keeps_every_note_when_sqlite_vec_takes_over()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f], ["cat note"] = [0f, 0f, 1f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig(VectorBackend.Blob) { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note", "tea note");

		rig.Reopen(VectorBackend.SqliteVec);
		var saved = await rig.SendAsync(new SaveMemory("cat note"));
		await rig.WaitForIndexAsync();

		Assert.Null(saved.Problem);
		Assert.Equal(["home note", "tea note", "cat note"], await rig.TextsAsync());
		var status = await rig.StatusAsync();
		Assert.Equal(("sqlite-vec", 0), (status.Store, status.MissingVectors));
		Assert.Equal(3, CountVectors(rig));
		Assert.Equal(["home note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
	}

	[SqliteVecFact]
	public async Task A_file_made_with_sqlite_vec_keeps_every_note_when_the_blob_store_takes_over()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f], ["cat note"] = [0f, 0f, 1f], ["dwelling"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig(VectorBackend.SqliteVec) { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note", "tea note");

		rig.Reopen(VectorBackend.Blob);
		var saved = await rig.SendAsync(new SaveMemory("cat note"));
		await rig.WaitForIndexAsync();

		Assert.Null(saved.Problem);
		Assert.Equal(["home note", "tea note", "cat note"], await rig.TextsAsync());
		var status = await rig.StatusAsync();
		Assert.Equal(("blob", 0), (status.Store, status.MissingVectors));
		Assert.Equal(3, rig.Scalar("SELECT count(*) FROM note_blob"));
		Assert.Equal(["home note"], (await rig.SendAsync(new SearchMemory("dwelling"))).Hits.Select(h => h.Text));
	}

	[SqliteVecFact]
	public async Task Notes_can_be_listed_and_forgotten_by_a_program_that_never_loads_sqlite_vec()
	{
		// The command line has no embedder: it opens the same kind of file, lists, adds and forgets, and never asks for the extension.
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f] };
		using var rig = new MemoryRig(VectorBackend.SqliteVec) { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("home note", "tea note");
		rig.Embedder = null;
		rig.Reopen(VectorBackend.Blob);

		Assert.Equal(["home note", "tea note"], await rig.TextsAsync());
		Assert.Equal(3, (await rig.SendAsync(new SaveMemory("cat note"))).Count);
		Assert.True((await rig.SendAsync(new ForgetMemory(1))).Forgotten);
		Assert.Equal(["tea note", "cat note"], await rig.TextsAsync());
	}

	[SqliteVecTheory]
	[InlineData(4_096)]
	[InlineData(10_000)]
	[InlineData(int.MaxValue)]
	public async Task A_very_large_limit_is_accepted_like_it_is_by_the_managed_store(int limit)
	{
		var vectors = new Dictionary<string, float[]> { ["weak"] = MemoryRig.Angle(0.6), ["strong"] = MemoryRig.Angle(0.96), ["compass heading"] = MemoryRig.Angle(1.0) };
		foreach (var backend in new[] { VectorBackend.Blob, VectorBackend.SqliteVec })
		{
			using var rig = new MemoryRig(backend) { Embedder = MemoryRig.Mapped(vectors, duplicate: 0.999) };
			await rig.SaveAllAsync("weak", "strong");

			var found = await rig.SendAsync(new SearchMemory("compass heading", limit));

			Assert.True(found.Problem is null, $"{backend}: {found.Problem}");
			Assert.Equal(["strong", "weak"], found.Hits.Select(h => h.Text));
		}
	}

	[Fact]
	public Task Blob_store_a_vector_of_only_zeros_does_not_break_saving_or_searching_and_never_counts_as_a_duplicate() =>
		ZeroVectorScenarioAsync(VectorBackend.Blob);

	[SqliteVecFact]
	public Task Sqlite_vec_a_vector_of_only_zeros_does_not_break_saving_or_searching_and_never_counts_as_a_duplicate() =>
		ZeroVectorScenarioAsync(VectorBackend.SqliteVec);

	/// <summary>
	/// The pooling of a text with no usable token gives zeros (see E5Pooling). Such a vector must not make a command throw, and must not turn
	/// two different notes into "the same fact". The cosine to a zero vector is undefined (sqlite-vec answers NULL); since fix round 1 the memory
	/// treats such a vector as no vector at all.
	/// </summary>
	static async Task ZeroVectorScenarioAsync(VectorBackend backend)
	{
		var vectors = new Dictionary<string, float[]>
		{
			["empty one"] = [0f, 0f, 0f],
			["empty two"] = [0f, 0f, 0f],
			["real note"] = [1f, 0f, 0f],
			["zero question"] = [0f, 0f, 0f],
			["real question"] = [1f, 0f, 0f],
		};
		using var rig = new MemoryRig(backend) { Embedder = MemoryRig.Mapped(vectors) };

		var first = await Record.ExceptionAsync(() => rig.SendAsync(new SaveMemory("empty one")));
		Assert.True(first is null, $"{backend}: saving the first note with a zero vector threw {first?.GetType().Name}: {first?.Message}");
		SaveResult? second = null;
		var secondError = await Record.ExceptionAsync(async () => second = await rig.SendAsync(new SaveMemory("empty two")));
		Assert.True(secondError is null, $"{backend}: saving a second note with a zero vector threw {secondError?.GetType().Name}: {secondError?.Message}");
		Assert.False(second!.Updated, $"{backend}: two notes with zero vectors were treated as the same fact");
		SaveResult? third = null;
		var thirdError = await Record.ExceptionAsync(async () => third = await rig.SendAsync(new SaveMemory("real note")));
		Assert.True(thirdError is null, $"{backend}: saving a normal note after zero vectors threw {thirdError?.GetType().Name}: {thirdError?.Message}");
		Assert.Equal(3, third!.Count);

		MemoryHits? zeroSearch = null;
		var zeroError = await Record.ExceptionAsync(async () => zeroSearch = await rig.SendAsync(new SearchMemory("zero question")));
		Assert.True(zeroError is null, $"{backend}: searching with a zero vector threw {zeroError?.GetType().Name}: {zeroError?.Message}");
		Assert.Empty(zeroSearch!.Hits);
		MemoryHits? realSearch = null;
		var realError = await Record.ExceptionAsync(async () => realSearch = await rig.SendAsync(new SearchMemory("real question")));
		Assert.True(realError is null, $"{backend}: a normal search after zero vectors threw {realError?.GetType().Name}: {realError?.Message}");
		Assert.Equal(["real note"], realSearch!.Hits.Select(h => h.Text));
	}

	// ---- fix round 1, S5: the connection does not keep SQL extension loading switched on ----

	[SqliteVecFact]
	public void After_the_library_is_loaded_the_connection_keeps_the_vec_functions_but_not_load_extension_from_sql()
	{
		// What the candidate order is (packaged path, beside the program, bare name last) cannot be seen from outside; this part can.
		var folder = Path.Combine(Path.GetTempPath(), "crewdaemon-vector-memory-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			using var database = new NoteDatabase(folder);
			database.Locked(db =>
			{
				var store = VectorStoreFactory.Create(db, VectorBackend.SqliteVec);
				Assert.Equal("sqlite-vec", store.Name);

				using (var version = db.Command("SELECT vec_version()"))
					Assert.StartsWith("v", (string)version.ExecuteScalar()!);
				var refused = Assert.Throws<SqliteException>(() =>
				{
					using var load = db.Command("SELECT load_extension('vec0')");
					load.ExecuteScalar();
				});
				Assert.Contains("not authorized", refused.Message, StringComparison.OrdinalIgnoreCase);
				return 0;
			});
		}
		finally
		{
			if (Directory.Exists(folder))
				Directory.Delete(folder, true);
		}
	}

	[SqliteVecFact]
	public async Task A_zero_vector_row_that_is_already_in_the_vec0_table_does_not_make_saves_or_searches_throw()
	{
		// A file written before the fix can hold such a row (the new code no longer stores one): its distance is NULL and must be skipped.
		var vectors = new Dictionary<string, float[]> { ["real note"] = [1f, 0f, 0f], ["another real note"] = MemoryRig.Angle(0.7), ["real question"] = [1f, 0f, 0f] };
		using var rig = new MemoryRig(VectorBackend.SqliteVec) { Embedder = MemoryRig.Mapped(vectors) };
		await rig.SaveAllAsync("real note");
		using (var connection = OpenWithVec(rig))
		{
			using var note = connection.CreateCommand();
			note.CommandText = "INSERT INTO notes(id, text, created_utc, text_hash, embedded) VALUES (99, 'an old empty vector', 1, x'00', 1)";
			note.ExecuteNonQuery();
			using var vector = connection.CreateCommand();
			vector.CommandText = "INSERT INTO note_vec(rowid, embedding) VALUES (99, @zero)";
			vector.Parameters.AddWithValue("@zero", new byte[3 * sizeof(float)]);
			vector.ExecuteNonQuery();
		}

		var found = await Record.ExceptionAsync(() => rig.SendAsync(new SearchMemory("real question")));
		SaveResult? saved = null;
		var saveError = await Record.ExceptionAsync(async () => saved = await rig.SendAsync(new SaveMemory("another real note")));

		Assert.Null(found);
		Assert.Null(saveError);
		Assert.Null(saved!.Problem);
		Assert.Contains("real note", (await rig.SendAsync(new SearchMemory("real question"))).Hits.Select(h => h.Text));
	}
}
