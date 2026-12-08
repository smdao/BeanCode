using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BeanCode.Harness.VectorMemory;

/// <summary>A saved note as it sits in the notes table.</summary>
/// <param name="Id">The record id.</param>
/// <param name="Text">The note on one line.</param>
/// <param name="CreatedUtc">When it was saved, in Unix seconds (UTC).</param>
/// <param name="Embedded">True when a vector exists for it under the current model.</param>
internal readonly record struct NoteRow(long Id, string Text, long CreatedUtc, bool Embedded)
{
	/// <summary>When the note was saved.</summary>
	public DateTimeOffset CreatedAt => DateTimeOffset.FromUnixTimeSeconds(CreatedUtc);
}

/// <summary>
/// The SQLite file <c>memory.db</c>: schema, notes, the meta values, transactions and the backup. There is one connection, opened by the
/// first command, and every access runs behind one lock; a change is made inside one transaction. A file that cannot be opened is never
/// written to or deleted: the commands report it, and the next command tries again.
/// </summary>
internal sealed class NoteDatabase(string dataPath) : IDisposable
{
	/// <summary>The file name in the data folder.</summary>
	public const string FileName = "memory.db";

	/// <summary>The meta key of the model the saved vectors were made with.</summary>
	public const string ModelIdKey = "model_id";

	/// <summary>The meta key of the length of the saved vectors.</summary>
	public const string DimensionKey = "dim";

	const string SchemaVersionKey = "schema_version";
	const string SchemaVersion = "1";
	const string BackupSuffix = ".bak";
	const int BusyTimeoutMilliseconds = 5_000;
	const string NoteColumns = "id, text, created_utc, embedded";

	static readonly string[] SchemaStatements =
	[
		"CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)",
		"CREATE TABLE IF NOT EXISTS notes (id INTEGER PRIMARY KEY, text TEXT NOT NULL, created_utc INTEGER NOT NULL, text_hash BLOB NOT NULL, embedded INTEGER NOT NULL DEFAULT 0)",
		"CREATE INDEX IF NOT EXISTS notes_by_time ON notes(created_utc, id)",
		"CREATE INDEX IF NOT EXISTS notes_by_hash ON notes(text_hash)",
	];

	readonly object _gate = new();
	SqliteConnection? _connection;
	SqliteTransaction? _transaction;
	bool _disposed;

	/// <summary>The full path of the database file.</summary>
	public string DatabasePath { get; } = Path.Combine(dataPath, FileName);

	/// <summary>The full path of the copy made before a rebuild.</summary>
	public string BackupPath => DatabasePath + BackupSuffix;

	// ---- lock and transaction ----

	/// <summary>Opens the file if needed and runs <paramref name="work"/> behind the lock. No transaction is open; use <see cref="InTransaction{T}"/> inside for a change.</summary>
	/// <exception cref="StoreUnavailableException">The file cannot be opened.</exception>
	public T Locked<T>(Func<NoteDatabase, T> work)
	{
		lock (_gate)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			Open();
			return work(this);
		}
	}

	/// <summary>The same with one transaction around <paramref name="work"/>: it commits when the work ends, and is undone when it throws.</summary>
	public T Write<T>(Func<NoteDatabase, T> work) => Locked(database => database.InTransaction(() => work(database)));

	/// <summary>Runs <paramref name="work"/> in one transaction. Call it only inside <see cref="Locked{T}"/>.</summary>
	public T InTransaction<T>(Func<T> work)
	{
		var connection = Connection;
		if (_transaction is not null)
			throw new InvalidOperationException("A transaction is already open.");
		using var transaction = connection.BeginTransaction(deferred: false);
		_transaction = transaction;
		try
		{
			var result = work();
			transaction.Commit();
			return result;
		}
		finally
		{
			_transaction = null;
		}
	}

	/// <summary>Runs <paramref name="work"/> in one transaction. Call it only inside <see cref="Locked{T}"/>.</summary>
	public void InTransaction(Action work) => InTransaction(() =>
	{
		work();
		return 0;
	});

	/// <summary>The open connection, for code that must configure it (loading the vector extension). Throws when the caller does not hold the lock.</summary>
	public SqliteConnection Connection =>
		Monitor.IsEntered(_gate) && _connection is { } connection ? connection : throw new InvalidOperationException("The memory file is used outside its lock.");

	/// <summary>A command on the open connection and the open transaction, for the code that runs inside <see cref="Locked{T}"/>.</summary>
	public SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
	{
		var command = Connection.CreateCommand();
		command.CommandText = sql;
		command.Transaction = _transaction;
		foreach (var (name, value) in parameters)
			command.Parameters.AddWithValue(name, value ?? DBNull.Value);
		return command;
	}

	/// <summary>Opens the connection on first use. A file that is not a database is detected by a read, before anything is written.</summary>
	void Open()
	{
		if (_connection is not null)
			return;
		try
		{
			Directory.CreateDirectory(dataPath);
			var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString());
			try
			{
				connection.Open();
				Prepare(connection);
			}
			catch
			{
				connection.Dispose();
				throw;
			}
			_connection = connection;
		}
		catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
		{
			throw new StoreUnavailableException(ex.Message, ex);
		}
	}

	static void Prepare(SqliteConnection connection)
	{
		// A read first: a file that is not a database fails here and has not been touched.
		Execute(connection, "SELECT count(*) FROM sqlite_master");
		Execute(connection, "PRAGMA journal_mode=WAL");
		Execute(connection, "PRAGMA synchronous=NORMAL");
		Execute(connection, string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout={BusyTimeoutMilliseconds}"));
		using var transaction = connection.BeginTransaction();
		foreach (var statement in SchemaStatements)
			Execute(connection, statement, transaction);
		Execute(connection, $"INSERT OR IGNORE INTO meta(key, value) VALUES ('{SchemaVersionKey}', '{SchemaVersion}')", transaction);
		transaction.Commit();
	}

	static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
	{
		using var command = connection.CreateCommand();
		command.CommandText = sql;
		command.Transaction = transaction;
		command.ExecuteNonQuery();
	}

	// ---- backup ----

	/// <summary>Copies the file to <see cref="BackupPath"/>, replacing the last copy. Call it inside <see cref="Locked{T}"/>, with no transaction open.</summary>
	public void Backup()
	{
		if (_transaction is not null)
			throw new InvalidOperationException("A backup cannot be made inside a transaction.");
		// The WAL holds the latest changes; moving them into the main file first makes the copy complete.
		using (var checkpoint = Command("PRAGMA wal_checkpoint(TRUNCATE)"))
			checkpoint.ExecuteNonQuery();
		File.Copy(DatabasePath, BackupPath, overwrite: true);
	}

	// ---- notes ----

	/// <summary>Adds a note and returns its id.</summary>
	public long Insert(string text, byte[] hash, long createdUtc, bool embedded)
	{
		using var command = Command("INSERT INTO notes(text, created_utc, text_hash, embedded) VALUES (@text, @created, @hash, @embedded) RETURNING id",
			("@text", text), ("@created", createdUtc), ("@hash", hash), ("@embedded", embedded ? 1L : 0L));
		return (long)command.ExecuteScalar()!;
	}

	/// <summary>Deletes a note. False when there is none with that id.</summary>
	public bool Delete(long id)
	{
		using var command = Command("DELETE FROM notes WHERE id = @id", ("@id", id));
		return command.ExecuteNonQuery() > 0;
	}

	/// <summary>The note with this id, or null.</summary>
	public NoteRow? Find(long id) => QueryOne($"SELECT {NoteColumns} FROM notes WHERE id = @id", ("@id", id));

	/// <summary>The newest note with exactly this text (by hash), or null.</summary>
	public NoteRow? FindByHash(byte[] hash) =>
		QueryOne($"SELECT {NoteColumns} FROM notes WHERE text_hash = @hash ORDER BY created_utc DESC, id DESC LIMIT 1", ("@hash", hash));

	/// <summary>A note with this text that was saved at exactly this time, or null. The import uses it to skip lines that are already stored.</summary>
	public NoteRow? FindByHashAndTime(byte[] hash, long createdUtc) =>
		QueryOne($"SELECT {NoteColumns} FROM notes WHERE text_hash = @hash AND created_utc = @created LIMIT 1", ("@hash", hash), ("@created", createdUtc));

	/// <summary>Every note, oldest first. The place in this list is the note's number.</summary>
	public IReadOnlyList<NoteRow> ReadAll()
	{
		using var command = Command($"SELECT {NoteColumns} FROM notes ORDER BY created_utc, id");
		using var reader = command.ExecuteReader();
		var rows = new List<NoteRow>();
		while (reader.Read())
			rows.Add(ReadRow(reader));
		return rows;
	}

	/// <summary>The texts of all notes, newest first.</summary>
	public IReadOnlyList<string> ReadTextsNewestFirst()
	{
		using var command = Command("SELECT text FROM notes ORDER BY created_utc DESC, id DESC");
		using var reader = command.ExecuteReader();
		var texts = new List<string>();
		while (reader.Read())
			texts.Add(reader.GetString(0));
		return texts;
	}

	/// <summary>Up to <paramref name="limit"/> notes that have no vector and an id above <paramref name="afterId"/>, by id. Walking by id means a note that cannot be embedded is not met again.</summary>
	public IReadOnlyList<NoteRow> ReadMissing(long afterId, int limit)
	{
		using var command = Command($"SELECT {NoteColumns} FROM notes WHERE embedded = 0 AND id > @after ORDER BY id LIMIT @limit", ("@after", afterId), ("@limit", (long)limit));
		using var reader = command.ExecuteReader();
		var rows = new List<NoteRow>();
		while (reader.Read())
			rows.Add(ReadRow(reader));
		return rows;
	}

	/// <summary>How many notes there are.</summary>
	public int Count() => (int)Scalar("SELECT count(*) FROM notes");

	/// <summary>How many notes have no vector.</summary>
	public int CountMissing() => (int)Scalar("SELECT count(*) FROM notes WHERE embedded = 0");

	/// <summary>The id of the note at this number (counting from 1, oldest first), or null.</summary>
	public long? IdOfNumber(int number)
	{
		if (number < 1)
			return null;
		using var command = Command("SELECT id FROM notes ORDER BY created_utc, id LIMIT 1 OFFSET @offset", ("@offset", (long)number - 1));
		return command.ExecuteScalar() is long id ? id : null;
	}

	/// <summary>The number of the note with this id (counting from 1, oldest first).</summary>
	public int NumberOf(long id) =>
		(int)Scalar("SELECT count(*) FROM notes WHERE (created_utc, id) <= (SELECT created_utc, id FROM notes WHERE id = @id)", ("@id", id));

	/// <summary>Records whether a vector exists for the note.</summary>
	public void SetEmbedded(long id, bool embedded)
	{
		using var command = Command("UPDATE notes SET embedded = @embedded WHERE id = @id", ("@embedded", embedded ? 1L : 0L), ("@id", id));
		command.ExecuteNonQuery();
	}

	/// <summary>Marks every note as having no vector.</summary>
	public void ClearEmbedded()
	{
		using var command = Command("UPDATE notes SET embedded = 0");
		command.ExecuteNonQuery();
	}

	/// <summary>True when at least one note is marked as having a vector.</summary>
	public bool HasEmbedded()
	{
		using var command = Command("SELECT 1 FROM notes WHERE embedded = 1 LIMIT 1");
		return command.ExecuteScalar() is not null;
	}

	// ---- meta and tables ----

	/// <summary>A value from the meta table, or null.</summary>
	public string? GetMeta(string key)
	{
		using var command = Command("SELECT value FROM meta WHERE key = @key", ("@key", key));
		return command.ExecuteScalar() as string;
	}

	/// <summary>Writes a value to the meta table.</summary>
	public void SetMeta(string key, string value)
	{
		using var command = Command("INSERT INTO meta(key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("@key", key), ("@value", value));
		command.ExecuteNonQuery();
	}

	/// <summary>Removes a value from the meta table.</summary>
	public void DeleteMeta(string key)
	{
		using var command = Command("DELETE FROM meta WHERE key = @key", ("@key", key));
		command.ExecuteNonQuery();
	}

	/// <summary>True when the file has a table (or virtual table) with this name.</summary>
	public bool TableExists(string name)
	{
		using var command = Command("SELECT 1 FROM sqlite_master WHERE name = @name", ("@name", name));
		return command.ExecuteScalar() is not null;
	}

	NoteRow? QueryOne(string sql, params (string Name, object? Value)[] parameters)
	{
		using var command = Command(sql, parameters);
		using var reader = command.ExecuteReader();
		return reader.Read() ? ReadRow(reader) : null;
	}

	long Scalar(string sql, params (string Name, object? Value)[] parameters)
	{
		using var command = Command(sql, parameters);
		return command.ExecuteScalar() is long value ? value : 0;
	}

	static NoteRow ReadRow(SqliteDataReader reader) => new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3) != 0);

	/// <summary>Closes the connection and releases the file. Later commands throw <see cref="ObjectDisposedException"/>.</summary>
	public void Dispose()
	{
		lock (_gate)
		{
			if (_disposed)
				return;
			_disposed = true;
			_connection?.Dispose();
			_connection = null;
		}
	}
}
