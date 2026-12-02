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
using Xunit;
using Xunit.Abstractions;

namespace BeanCode.Tests;

/// <summary>
/// A thousand notes, the size the requirement names. The fake embedder costs nothing, so these times are those of the store alone;
/// the real model's cost (and the on-device speed) cannot be measured offline. The limits are generous, to catch a store that is
/// slow by an order of magnitude, not to rank machines.
/// </summary>
public class ScaleTests(ITestOutputHelper output)
{
	const int Notes = 1_000;

	static string[] ManyLines() => [.. Enumerable.Range(0, Notes).Select(i =>
		$"- {new DateTime(2025, 7, 1, 0, 0, 0).AddMinutes(i * 7).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} · fact {i} about topic{i % 40} and person{i % 17} with detail{i * 31 % 1009}")];

	static IEnumerable<VectorBackend> Backends()
	{
		yield return VectorBackend.Blob;
		if (VectorStoreFactory.IsSqliteVecAvailable())
			yield return VectorBackend.SqliteVec;
	}

	[Fact]
	public async Task A_thousand_notes_are_imported_searched_and_forgotten_within_a_generous_time()
	{
		foreach (var backend in Backends())
		{
			using var rig = new MemoryRig(backend);
			Directory.CreateDirectory(rig.Folder);
			var path = Path.Combine(rig.Folder, "memory.md");
			await File.WriteAllLinesAsync(path, ManyLines());

			var watch = Stopwatch.StartNew();
			var imported = await rig.SendAsync(new ImportLegacyNotes(path));
			var importTime = watch.Elapsed;
			Assert.Null(imported.Problem);
			Assert.Equal(Notes, imported.Imported);
			Assert.Equal(Notes, (await rig.StatusAsync()).Notes);
			Assert.Equal(0, (await rig.StatusAsync()).MissingVectors);

			watch.Restart();
			var found = await rig.SendAsync(new SearchMemory("something about topic7 and person3"));
			var searchTime = watch.Elapsed;
			Assert.Null(found.Problem);
			Assert.NotEmpty(found.Hits);

			watch.Restart();
			Assert.True((await rig.SendAsync(new ForgetMemory(500))).Forgotten);
			var forgetTime = watch.Elapsed;

			output.WriteLine($"{backend}: import {importTime.TotalMilliseconds:0} ms, search {searchTime.TotalMilliseconds:0} ms, forget {forgetTime.TotalMilliseconds:0} ms");
			Assert.True(importTime < TimeSpan.FromSeconds(20), $"{backend}: import of {Notes} notes took {importTime.TotalSeconds:0.0} s");
			Assert.True(searchTime < TimeSpan.FromSeconds(3), $"{backend}: search over {Notes} notes took {searchTime.TotalSeconds:0.0} s");
			Assert.True(forgetTime < TimeSpan.FromSeconds(3), $"{backend}: forget took {forgetTime.TotalSeconds:0.0} s");
		}
	}

	[Fact]
	public async Task A_thousand_notes_without_vectors_are_rebuilt_in_batches_with_progress_and_nothing_lost()
	{
		foreach (var backend in Backends())
		{
			using var rig = new MemoryRig(backend);
			rig.Hashing.ReturnNull = true;
			Directory.CreateDirectory(rig.Folder);
			var path = Path.Combine(rig.Folder, "memory.md");
			await File.WriteAllLinesAsync(path, ManyLines());
			await rig.SendAsync(new ImportLegacyNotes(path));
			Assert.Equal(Notes, (await rig.StatusAsync()).MissingVectors);
			rig.Hashing.ReturnNull = false;

			var watch = Stopwatch.StartNew();
			var rebuilt = await rig.SendAsync(new ReindexMemory());
			var rebuildTime = watch.Elapsed;

			output.WriteLine($"{backend}: rebuild of {Notes} notes {rebuildTime.TotalMilliseconds:0} ms");
			Assert.Equal(Notes, rebuilt.Embedded);
			Assert.Equal(0, (await rig.StatusAsync()).MissingVectors);
			var progress = rig.Events.OfType<MemoryReindexProgress>().ToList();
			Assert.Equal((int)Math.Ceiling(Notes / 16.0), progress.Count);
			Assert.Equal(progress.Select(p => p.Done).Order(), progress.Select(p => p.Done)); // progress only grows
			Assert.Equal((Notes, Notes), (progress[^1].Done, progress[^1].Total));
			Assert.True(rebuildTime < TimeSpan.FromSeconds(30), $"{backend}: rebuild took {rebuildTime.TotalSeconds:0.0} s");
		}
	}

	[Fact]
	public async Task Many_mixed_commands_at_once_leave_every_note_with_exactly_one_vector_on_the_managed_store()
	{
		using var rig = new MemoryRig(VectorBackend.Blob);
		await MixedCommandsAsync(rig);

		Assert.Equal(
			Ids(rig, "SELECT id FROM notes WHERE embedded = 1 ORDER BY id"),
			Ids(rig, "SELECT id FROM note_blob ORDER BY id"));
	}

	[SqliteVecFact]
	public async Task Many_mixed_commands_at_once_leave_every_note_with_exactly_one_vector_on_sqlite_vec()
	{
		using var rig = new MemoryRig(VectorBackend.SqliteVec);
		await MixedCommandsAsync(rig);

		using var connection = rig.OpenSecond();
		connection.EnableExtensions(true);
		connection.LoadExtension("vec0");
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT rowid FROM note_vec ORDER BY rowid";
		var vectorIds = new List<long>();
		using (var reader = command.ExecuteReader())
		{
			while (reader.Read())
				vectorIds.Add(reader.GetInt64(0));
		}
		Assert.Equal(Ids(rig, "SELECT id FROM notes WHERE embedded = 1 ORDER BY id"), vectorIds);
	}

	/// <summary>Four workers save, repeat, forget, search and read at the same time; nothing may throw, and a rebuild at the end must find nothing missing.</summary>
	static async Task MixedCommandsAsync(MemoryRig rig)
	{
		var errors = new List<string>();
		async Task Worker(int seed)
		{
			var random = new Random(seed);
			for (var step = 0; step < 60; step++)
			{
				try
				{
					switch (random.Next(7))
					{
						case 0 or 1 or 2:
							await rig.SendAsync(new SaveMemory($"worker {seed} thought {random.Next(25)} about subject{random.Next(8)}"));
							break;
						case 3:
							await rig.SendAsync(new ForgetMemory(random.Next(1, 12)));
							break;
						case 4:
							await rig.SendAsync(new SearchMemory($"subject{random.Next(8)} thought"));
							break;
						case 5:
							await rig.SendAsync(new GetRecentMemories(300));
							break;
						default:
							await rig.SendAsync(new GetMemoryStatus());
							break;
					}
				}
				catch (Exception ex)
				{
					lock (errors)
						errors.Add($"worker {seed} step {step}: {ex.GetType().Name}: {ex.Message}");
				}
			}
		}

		await Task.WhenAll(Enumerable.Range(1, 4).Select(Worker));
		Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
		await rig.SendAsync(new ReindexMemory());
		var status = await rig.StatusAsync();
		Assert.Null(status.Problem);
		Assert.Equal(0, status.MissingVectors);
	}

	static List<long> Ids(MemoryRig rig, string sql)
	{
		using var connection = rig.OpenSecond();
		using var command = connection.CreateCommand();
		command.CommandText = sql;
		using var reader = command.ExecuteReader();
		var ids = new List<long>();
		while (reader.Read())
			ids.Add(reader.GetInt64(0));
		return ids;
	}
}
