using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A rebuild gives a vector to every note that has none. One note can get none for its own reasons (the pooling of a text with no usable token
/// gives zeros, and the memory treats zeros as no vector); that note must not block the others. Only several misses in a row mean that the
/// model is not there, and then the rebuild stops quietly. Each scenario runs on the managed store and on sqlite-vec.
/// </summary>
public class ReindexMissTests
{
	const int MaxConsecutiveMisses = 3;

	[Fact]
	public Task Blob_store_a_note_with_a_zero_vector_does_not_block_the_notes_after_it() => ZeroNoteInFrontAsync(VectorBackend.Blob);

	[SqliteVecFact]
	public Task Sqlite_vec_a_note_with_a_zero_vector_does_not_block_the_notes_after_it() => ZeroNoteInFrontAsync(VectorBackend.SqliteVec);

	[Fact]
	public Task Blob_store_misses_in_a_row_stop_the_run_after_exactly_three_asks() => ThreeMissesAsync(VectorBackend.Blob);

	[SqliteVecFact]
	public Task Sqlite_vec_misses_in_a_row_stop_the_run_after_exactly_three_asks() => ThreeMissesAsync(VectorBackend.SqliteVec);

	[Fact]
	public Task Blob_store_a_hit_between_misses_starts_the_count_again() => HitResetsTheCountAsync(VectorBackend.Blob);

	[SqliteVecFact]
	public Task Sqlite_vec_a_hit_between_misses_starts_the_count_again() => HitResetsTheCountAsync(VectorBackend.SqliteVec);

	[Fact]
	public Task Blob_store_an_embedder_that_answers_null_for_everything_is_asked_three_times_and_the_run_ends() => NullForEverythingAsync(VectorBackend.Blob);

	[SqliteVecFact]
	public Task Sqlite_vec_an_embedder_that_answers_null_for_everything_is_asked_three_times_and_the_run_ends() => NullForEverythingAsync(VectorBackend.SqliteVec);

	/// <summary>Zeros for the texts that start with "empty", a real vector for the others ("... two" is a little off the question's direction, so the ranking is not a tie).</summary>
	static float[]? ZerosOrReal(string text, EmbedKind kind) =>
		text.StartsWith("empty", StringComparison.Ordinal) ? [0f, 0f, 0f] : text.EndsWith("two", StringComparison.Ordinal) ? MemoryRig.Angle(0.9) : [1f, 0f, 0f];

	/// <summary>A rig whose notes were all saved while the model was missing, so every note is waiting for a vector.</summary>
	static async Task<MemoryRig> RigWithMissingNotesAsync(VectorBackend backend, params string[] notes)
	{
		var rig = new MemoryRig(backend);
		rig.Hashing.ReturnNull = true;
		await rig.SaveAllAsync(notes);
		Assert.Equal(notes.Length, (await rig.StatusAsync()).MissingVectors);
		rig.Hashing.ReturnNull = false;
		return rig;
	}

	static int PassageAsks(MemoryRig rig, string text) => rig.Hashing.Calls.Count(c => c.Kind == EmbedKind.Passage && c.Text == text);

	static async Task ZeroNoteInFrontAsync(VectorBackend backend)
	{
		using var rig = await RigWithMissingNotesAsync(backend, "empty note", "real note one", "real note two");
		rig.Hashing.Override = ZerosOrReal;
		var asksBefore = rig.Hashing.Calls.Count;

		var rebuilt = await rig.SendAsync(new ReindexMemory());

		// The zero note is skipped, the two real notes get their vectors; the count of missing vectors is the one in the database.
		Assert.Null(rebuilt.Problem);
		Assert.Equal(2, rebuilt.Embedded);
		var status = await rig.StatusAsync();
		Assert.Equal((3, 1), (status.Notes, status.MissingVectors));
		var finished = Assert.Single(rig.Events.OfType<MemoryReindexed>());
		Assert.Equal((2, 1), (finished.Embedded, finished.Missing));
		Assert.Equal(3, rig.Hashing.Calls.Count - asksBefore); // each note was asked exactly once in this run: the skipped note is not retried
		Assert.Equal(1, PassageAsks(rig, "empty note") - 1);
		Assert.Equal(2, rig.Scalar("SELECT count(*) FROM notes WHERE embedded = 1"));
		Assert.Equal(0, rig.Scalar("SELECT embedded FROM notes WHERE text = 'empty note'"));
		// The skipped note is found by words, the others by meaning too.
		Assert.Equal(["empty note"], (await rig.SendAsync(new SearchMemory("empty"))).Hits.Select(h => h.Text));
		Assert.Equal(["real note one", "real note two"], (await rig.SendAsync(new SearchMemory("question about notes"))).Hits.Select(h => h.Text));

		// Next run: only the skipped note is asked about, once, and it still gets none.
		var callsBeforeSecond = rig.Hashing.Calls.Count;
		var second = await rig.SendAsync(new ReindexMemory());
		Assert.Equal(0, second.Embedded);
		Assert.Equal(1, rig.Hashing.Calls.Count - callsBeforeSecond);
		Assert.Equal(1, (await rig.StatusAsync()).MissingVectors);

		// Once the model gives a real vector for it, the skipped note is filled in.
		rig.Hashing.Override = (_, _) => [1f, 0f, 0f];
		Assert.Equal(1, (await rig.SendAsync(new ReindexMemory())).Embedded);
		Assert.Equal(0, (await rig.StatusAsync()).MissingVectors);
	}

	static async Task ThreeMissesAsync(VectorBackend backend)
	{
		using var rig = await RigWithMissingNotesAsync(backend, "empty one", "empty two", "empty three", "real note");
		rig.Hashing.Override = ZerosOrReal;
		var asksBefore = rig.Hashing.Calls.Count;

		var rebuilt = await rig.SendAsync(new ReindexMemory());

		// Three in a row and the run gives up: the real note behind them is not even asked about, and nothing was stored.
		Assert.Equal(0, rebuilt.Embedded);
		Assert.Equal(MaxConsecutiveMisses, rig.Hashing.Calls.Count - asksBefore);
		Assert.Equal(0, PassageAsks(rig, "real note") - 1);
		Assert.Equal(4, (await rig.StatusAsync()).MissingVectors);
		var finished = Assert.Single(rig.Events.OfType<MemoryReindexed>());
		Assert.Equal((0, 4), (finished.Embedded, finished.Missing));
	}

	static async Task HitResetsTheCountAsync(VectorBackend backend)
	{
		// miss, miss, hit, miss, miss, hit: never three in a row, so the whole list is walked.
		using var rig = await RigWithMissingNotesAsync(backend, "empty one", "empty two", "real one", "empty three", "empty four", "real two");
		rig.Hashing.Override = ZerosOrReal;
		var asksBefore = rig.Hashing.Calls.Count;

		var rebuilt = await rig.SendAsync(new ReindexMemory());

		Assert.Equal(2, rebuilt.Embedded);
		Assert.Equal(6, rig.Hashing.Calls.Count - asksBefore);
		var status = await rig.StatusAsync();
		Assert.Equal((6, 4), (status.Notes, status.MissingVectors));
		var finished = Assert.Single(rig.Events.OfType<MemoryReindexed>());
		Assert.Equal((2, 4), (finished.Embedded, finished.Missing));
	}

	static async Task NullForEverythingAsync(VectorBackend backend)
	{
		using var rig = await RigWithMissingNotesAsync(backend, "note one", "note two", "note three", "note four", "note five");
		rig.Hashing.ReturnNull = true; // the model is not there at all
		var asksBefore = rig.Hashing.Calls.Count;

		var rebuilt = await rig.SendAsync(new ReindexMemory()).WaitAsync(TimeSpan.FromSeconds(10)); // it ends: no loop

		Assert.Null(rebuilt.Problem);
		Assert.Equal(0, rebuilt.Embedded);
		Assert.Equal(MaxConsecutiveMisses, rig.Hashing.Calls.Count - asksBefore);
		var status = await rig.StatusAsync();
		Assert.Equal((5, 5, false), (status.Notes, status.MissingVectors, status.Reindexing));
		var finished = Assert.Single(rig.Events.OfType<MemoryReindexed>());
		Assert.Equal((0, 5), (finished.Embedded, finished.Missing));
		Assert.Equal(["note three"], (await rig.SendAsync(new SearchMemory("three"))).Hits.Select(h => h.Text));
	}
}
