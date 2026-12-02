using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Globalization;

namespace BeanCode.Harness.Tools;

/// <summary>
/// The SQLite file <c>beancode.db</c> in a client's data folder: scheduled jobs (CronJob), linked sessions (LinkedSession) and the reports
/// waiting for a parent session (SessionNote). It is opened like <c>memory.db</c>: no pooling, WAL, a busy timeout, and the tables are
/// created in one transaction. Every command opens its own short connection, so many clients (and processes) can share one file; SQLite
/// serialises their writes. A file that cannot be opened is never deleted: the caller gets an <see cref="IOException"/>.
/// </summary>
internal static class BeanCodeDatabase
{
	/// <summary>The file name in the data folder.</summary>
	public const string FileName = "beancode.db";

	const int BusyTimeoutMilliseconds = 5_000;

	static readonly string[] SchemaStatements =
	[
		"""
		CREATE TABLE IF NOT EXISTS CronJob (
			CronJobID    TEXT PRIMARY KEY,
			Prompt       TEXT NOT NULL,
			Cron         TEXT,
			RunAt        TEXT,
			EverySeconds INTEGER,
			Dynamic      INTEGER NOT NULL DEFAULT 0,
			LastRun      TEXT,
			ExpiresAt    TEXT,
			CreatedAt    TEXT NOT NULL,
			CreatedBy    TEXT,
			UpdatedAt    TEXT,
			UpdatedBy    TEXT
		)
		""",
		"""
		CREATE TABLE IF NOT EXISTS LinkedSession (
			SessionID       TEXT PRIMARY KEY,
			ParentSessionID TEXT NOT NULL,
			Name            TEXT,
			Title           TEXT,
			Status          TEXT,
			LastReport      TEXT,
			Cost            REAL,
			CreatedAt       TEXT NOT NULL,
			CreatedBy       TEXT,
			UpdatedAt       TEXT,
			UpdatedBy       TEXT
		)
		""",
		"""
		CREATE TABLE IF NOT EXISTS SessionNote (
			SessionNoteID   TEXT PRIMARY KEY,
			ParentSessionID TEXT NOT NULL,
			FromSessionID   TEXT NOT NULL,
			Report          TEXT,
			CreatedAt       TEXT NOT NULL,
			CreatedBy       TEXT,
			UpdatedAt       TEXT,
			UpdatedBy       TEXT
		)
		""",
		"CREATE INDEX IF NOT EXISTS LinkedSessionByParent ON LinkedSession(ParentSessionID)",
		"CREATE INDEX IF NOT EXISTS SessionNoteByParent ON SessionNote(ParentSessionID, CreatedAt)",
	];

	// A path whose schema was made in this process; the file is checked again in case it was deleted.
	static readonly ConcurrentDictionary<string, bool> Prepared = new(StringComparer.Ordinal);

	/// <summary>Opens a connection to the file, creating it and its tables when needed. The caller disposes it.</summary>
	/// <exception cref="IOException">The file cannot be opened or is not a database.</exception>
	public static SqliteConnection Open(string path)
	{
		SqliteConnection? connection = null;
		try
		{
			var directory = Path.GetDirectoryName(Path.GetFullPath(path));
			if (!string.IsNullOrEmpty(directory))
				Directory.CreateDirectory(directory);
			connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
			connection.Open();
			Execute(connection, string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout={BusyTimeoutMilliseconds}"));
			if (!Prepared.ContainsKey(path) || !File.Exists(path))
			{
				// A read first: a file that is not a database fails here and has not been touched.
				Execute(connection, "SELECT count(*) FROM sqlite_master");
				Execute(connection, "PRAGMA journal_mode=WAL");
				Execute(connection, "PRAGMA synchronous=NORMAL");
				using var transaction = connection.BeginTransaction();
				foreach (var statement in SchemaStatements)
					Execute(connection, statement, transaction);
				transaction.Commit();
				Prepared[path] = true;
			}
			return connection;
		}
		catch (Exception ex) when (ex is SqliteException or UnauthorizedAccessException)
		{
			connection?.Dispose();
			throw new IOException($"The database {path} cannot be used: {ex.Message}", ex);
		}
		catch
		{
			connection?.Dispose();
			throw;
		}
	}

	/// <summary>Runs <paramref name="work"/> on a new connection inside one write transaction.</summary>
	/// <exception cref="IOException">The file cannot be used.</exception>
	public static T Write<T>(string path, Func<SqliteConnection, SqliteTransaction, T> work)
	{
		using var connection = Open(path);
		try
		{
			// The write lock is taken at the start (like BEGIN IMMEDIATE), so two clients never fail on a lock upgrade.
			using var transaction = connection.BeginTransaction(deferred: false);
			var result = work(connection, transaction);
			transaction.Commit();
			return result;
		}
		catch (SqliteException ex)
		{
			throw new IOException($"The database {path} cannot be written: {ex.Message}", ex);
		}
	}

	/// <summary>Runs <paramref name="work"/> on a new connection, without a transaction.</summary>
	public static T Read<T>(string path, Func<SqliteConnection, T> work)
	{
		using var connection = Open(path);
		try
		{
			return work(connection);
		}
		catch (SqliteException ex)
		{
			throw new IOException($"The database {path} cannot be read: {ex.Message}", ex);
		}
	}

	/// <summary>A command with named parameters; a null value becomes SQL NULL.</summary>
	public static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
	{
		var command = connection.CreateCommand();
		command.CommandText = sql;
		command.Transaction = transaction;
		foreach (var (name, value) in parameters)
			command.Parameters.AddWithValue(name, value ?? DBNull.Value);
		return command;
	}

	/// <summary>A date as saved: ISO-8601, UTC.</summary>
	public static string? Text(DateTime? value) => value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

	/// <summary>A saved date as local time, or null.</summary>
	public static DateTime? Date(object value) => value is string text && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
		? date.ToLocalTime()
		: null;

	static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
	{
		using var command = connection.CreateCommand();
		command.CommandText = sql;
		command.Transaction = transaction;
		command.ExecuteNonQuery();
	}
}
