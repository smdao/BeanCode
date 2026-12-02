using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BeanCode.Harness.VectorMemory;

/// <summary>
/// Moves the notes of the old <c>memory.md</c> into the database. The old file is deleted for good, so the order matters: all new notes are
/// written in one transaction; after it committed, every note of the file is looked up again; only when the file has no unreadable line and
/// every note is there is the file deleted. Otherwise it stays and the import runs again at the next start. A repeated import adds nothing:
/// a line that is already stored is skipped, and so is a line that was moved before and has been forgotten or replaced since, because the
/// lines that were moved are recorded in the same transaction as the notes themselves.
/// </summary>
internal sealed class ImportLegacyNotesHandler(MemoryContext context) : MemoryCommandHandler<ImportLegacyNotes, ImportResult>(context)
{
	/// <summary>The meta key of the lines that were moved, one <see cref="Line.Key"/> per row of the text.</summary>
	const string MovedKey = "legacy_moved";

	const char KeySeparator = '\n';
	const string UndatedKey = "undated";

	/// <summary>A note line of the file with the hash of its text. A dated line is the same note when text and time match; an undated one has
	/// the time of the file, which changes when the file is edited, so its text alone identifies it.</summary>
	sealed record Line(LegacyNote Note, byte[] Hash)
	{
		public string Key { get; } = Convert.ToHexString(Hash) + ":" + (Note.Dated ? Note.CreatedUtc.ToString(CultureInfo.InvariantCulture) : UndatedKey);
	}

	protected override async Task<ImportResult> Handle(ImportLegacyNotes command, CancellationToken ct)
	{
		if (!File.Exists(command.Path))
			return new ImportResult(0);

		try
		{
			var file = LegacyNotesReader.Read(command.Path, UndatedTime(command.Path));
			var lines = file.Notes.Select(note => new Line(note, NoteText.Hash(note.Text))).ToList();
			var inserted = await ImportAsync(lines, ct).ConfigureAwait(false);
			Finish(command.Path, file, lines);
			return new ImportResult(inserted);
		}
		catch (Exception ex) when (ex is SqliteException or StoreUnavailableException or IOException or UnauthorizedAccessException)
		{
			Context.Publish(new LegacyImportFailed(ex.Message));
			throw;
		}
	}

	protected override ImportResult Fail(string problem) => new(0) { Problem = problem };

	/// <summary>The time for the notes without a date: when the file was last written, or now when that cannot be read.</summary>
	long UndatedTime(string path)
	{
		try
		{
			return new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToUnixTimeSeconds();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
		{
			return Context.NowUtc;
		}
	}

	async Task<int> ImportAsync(List<Line> lines, CancellationToken ct)
	{
		var fresh = Context.Database.Locked(database =>
		{
			var moved = LoadMoved(database);
			return lines.Where(l => !moved.Contains(l.Key) && !IsStored(database, l)).ToList();
		});

		// Vectors are made outside the lock, and only while the model answers; a note without one is found by words and filled in later.
		var embedder = Context.Embedder;
		var vectors = new float[]?[fresh.Count];
		for (var i = 0; embedder is not null && i < fresh.Count; i++)
		{
			vectors[i] = await Context.TryEmbedAsync(embedder, fresh[i].Note.Text, EmbedKind.Passage, ct).ConfigureAwait(false);
			if (vectors[i] is null)
				break;
		}
		ct.ThrowIfCancellationRequested();

		var (inserted, reindex) = Context.Database.Locked(database => Write(database, lines, fresh, vectors, embedder));
		if (reindex)
			Context.StartReindex();
		return inserted;
	}

	(int Inserted, bool ReindexNeeded) Write(NoteDatabase database, List<Line> lines, List<Line> fresh, float[]?[] vectors, ITextEmbedder? embedder)
	{
		var length = vectors.FirstOrDefault(v => v is not null)?.Length;
		var store = length is not null || database.HasEmbedded() ? Context.Vectors : null;
		var reindex = embedder is not null && length is { } dimension && Context.Binding.Apply(store!, embedder.ModelId, dimension);

		var inserted = database.InTransaction(() =>
		{
			var count = 0;
			for (var i = 0; i < fresh.Count; i++)
			{
				var line = fresh[i];
				// The same line twice in the file is stored once.
				if (IsStored(database, line))
					continue;
				var vector = vectors[i] is { } v && v.Length == length ? v : null;
				var id = database.Insert(line.Note.Text, line.Hash, line.Note.CreatedUtc, vector is not null);
				if (vector is not null)
				{
					store!.EnsureTable(vector.Length);
					store.Put(id, vector);
				}
				count++;
			}

			// Every line of the file that is stored now counts as moved, whatever happens to the note later: a retry (the file stays while
			// one of its lines cannot be read) must not bring back a note the user forgot or that a newer note replaced.
			var moved = LoadMoved(database);
			var before = moved.Count;
			foreach (var line in lines)
			{
				if (!moved.Contains(line.Key) && IsStored(database, line))
					moved.Add(line.Key);
			}
			if (moved.Count != before)
				database.SetMeta(MovedKey, string.Join(KeySeparator, moved));
			return count;
		});
		return (inserted, reindex);
	}

	/// <summary>Checks that everything is stored, then deletes the old file; or keeps it and says why.</summary>
	void Finish(string path, LegacyFile file, List<Line> lines)
	{
		var missing = Context.Database.Locked(database =>
		{
			var moved = LoadMoved(database);
			return lines.Count(l => !moved.Contains(l.Key) && !IsStored(database, l));
		});

		if (file.FailedLines.Count > 0)
		{
			var numbers = string.Join(", ", file.FailedLines.Select(n => n.ToString(CultureInfo.InvariantCulture)));
			Context.Publish(new LegacyImportFailed($"Lines {numbers} of the old notes file could not be read. The other notes were moved; the file was kept."));
			return;
		}
		if (missing > 0)
		{
			Context.Publish(new LegacyImportFailed($"{missing} note(s) of the old notes file were not found after the import. The file was kept."));
			return;
		}

		File.Delete(path);
		Context.Publish(new LegacyNotesImported(file.Notes.Count));
	}

	/// <summary>True when the note of the line is in the database: the same text at the same time, or for a line without a date the same text.</summary>
	static bool IsStored(NoteDatabase database, Line line) =>
		line.Note.Dated
			? database.FindByHashAndTime(line.Hash, line.Note.CreatedUtc) is not null
			: database.FindByHash(line.Hash) is not null;

	static HashSet<string> LoadMoved(NoteDatabase database) =>
		new((database.GetMeta(MovedKey) ?? "").Split(KeySeparator, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
}
