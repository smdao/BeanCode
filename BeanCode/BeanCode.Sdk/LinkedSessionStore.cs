using BeanCode.Harness.Tools;
using Microsoft.Data.Sqlite;

namespace BeanCode.Sdk;

/// <summary>A report a child session sent to its parent, waiting to be delivered.</summary>
internal sealed record SessionNoteRow(string Id, string ParentSessionId, string FromSessionId, string Report, DateTime CreatedAt);

/// <summary>
/// The tables LinkedSession and SessionNote of <c>beancode.db</c>: who started whom, how each child is doing, and the reports that wait for a parent.
/// Every command is one transaction on its own connection, so clients of one app (and of several) can use the file together.
/// </summary>
internal sealed class LinkedSessionStore(string path)
{
	const string Columns = "SessionID, ParentSessionID, Name, Title, Status, LastReport, Cost, CreatedAt, UpdatedAt";

	/// <summary>The status as saved.</summary>
	public static string StatusText(SessionStatus status) => status switch
	{
		SessionStatus.Queued => "queued",
		SessionStatus.Running => "running",
		SessionStatus.WaitingUser => "waiting_user",
		SessionStatus.Idle => "idle",
		SessionStatus.Failed => "failed",
		_ => "stopped",
	};

	static SessionStatus StatusOf(string? text) => text switch
	{
		"queued" => SessionStatus.Queued,
		"running" => SessionStatus.Running,
		"waiting_user" => SessionStatus.WaitingUser,
		"idle" => SessionStatus.Idle,
		"failed" => SessionStatus.Failed,
		_ => SessionStatus.Stopped,
	};

	/// <summary>Adds a child. <paramref name="actor"/> is the session that made the row (the parent).</summary>
	public void Insert(LinkedSessionInfo info, string? actor) => BeanCodeDatabase.Write(path, (connection, transaction) =>
	{
		using var command = BeanCodeDatabase.Command(connection, transaction,
			"INSERT INTO LinkedSession(SessionID, ParentSessionID, Name, Title, Status, LastReport, Cost, CreatedAt, CreatedBy) VALUES (@id, @parent, @name, @title, @status, @report, @cost, @created, @by)",
			("@id", info.SessionId), ("@parent", info.ParentSessionId), ("@name", info.Name), ("@title", info.Title), ("@status", StatusText(info.Status)),
			("@report", info.LastReport), ("@cost", info.Cost), ("@created", BeanCodeDatabase.Text(info.CreatedAt)), ("@by", actor));
		return command.ExecuteNonQuery();
	});

	/// <summary>Saves the state of a child: status, last report and cost (a null report or cost leaves the saved one).</summary>
	public void Update(string sessionId, SessionStatus status, string? report, double? cost, string? actor) => BeanCodeDatabase.Write(path, (connection, transaction) =>
	{
		using var command = BeanCodeDatabase.Command(connection, transaction,
			"UPDATE LinkedSession SET Status = @status, LastReport = COALESCE(@report, LastReport), Cost = COALESCE(@cost, Cost), UpdatedAt = @now, UpdatedBy = @by WHERE SessionID = @id",
			("@status", StatusText(status)), ("@report", report), ("@cost", cost), ("@now", BeanCodeDatabase.Text(DateTime.Now)), ("@by", actor), ("@id", sessionId));
		return command.ExecuteNonQuery();
	});

	/// <summary>The child with this id, or null.</summary>
	public LinkedSessionInfo? Find(string sessionId) =>
		BeanCodeDatabase.Read(path, connection => Query(connection, "WHERE SessionID = @id", ("@id", sessionId))).FirstOrDefault();

	/// <summary>The children of a parent, oldest first.</summary>
	public IReadOnlyList<LinkedSessionInfo> Children(string parentSessionId) =>
		BeanCodeDatabase.Read(path, connection => Query(connection, "WHERE ParentSessionID = @parent", ("@parent", parentSessionId)));

	/// <summary>The total cost of the children of a parent.</summary>
	public double TotalCost(string parentSessionId) => BeanCodeDatabase.Read(path, connection =>
	{
		using var command = BeanCodeDatabase.Command(connection, null, "SELECT COALESCE(SUM(Cost), 0) FROM LinkedSession WHERE ParentSessionID = @parent", ("@parent", parentSessionId));
		return Convert.ToDouble(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
	});

	/// <summary>
	/// A restart: a child that was running, queued or waiting for the user is not running any more. Returns how many rows changed. With <paramref name="parentSessionId"/>
	/// only the children of that parent change.
	/// </summary>
	public int StopRunningOnStartup(string? parentSessionId = null) => BeanCodeDatabase.Write(path, (connection, transaction) =>
	{
		using var command = BeanCodeDatabase.Command(connection, transaction,
			"UPDATE LinkedSession SET Status = 'stopped', UpdatedAt = @now WHERE Status IN ('running', 'queued', 'waiting_user') AND (@parent IS NULL OR ParentSessionID = @parent)",
			("@now", BeanCodeDatabase.Text(DateTime.Now)), ("@parent", parentSessionId));
		return command.ExecuteNonQuery();
	});

	/// <summary>The conversation id of a session changed: every row that points to the old id points to the new one (the session, its children, the notes, the jobs it created).</summary>
	public void Rename(string oldId, string newId)
	{
		if (string.Equals(oldId, newId, StringComparison.Ordinal))
			return;
		BeanCodeDatabase.Write(path, (connection, transaction) =>
		{
			var changed = 0;
			foreach (var sql in new[]
			{
				"UPDATE LinkedSession SET SessionID = @new WHERE SessionID = @old",
				"UPDATE LinkedSession SET ParentSessionID = @new WHERE ParentSessionID = @old",
				"UPDATE LinkedSession SET CreatedBy = @new WHERE CreatedBy = @old",
				"UPDATE SessionNote SET ParentSessionID = @new WHERE ParentSessionID = @old",
				"UPDATE SessionNote SET FromSessionID = @new, CreatedBy = @new WHERE FromSessionID = @old",
				"UPDATE CronJob SET CreatedBy = @new WHERE CreatedBy = @old",
				"UPDATE CronJob SET UpdatedBy = @new WHERE UpdatedBy = @old",
			})
			{
				using var command = BeanCodeDatabase.Command(connection, transaction, sql, ("@old", oldId), ("@new", newId));
				changed += command.ExecuteNonQuery();
			}
			return changed;
		});
	}

	/// <summary>Saves a report that waits for the parent. The row's creator is the child.</summary>
	public string AddNote(string parentSessionId, string fromSessionId, string report) => BeanCodeDatabase.Write(path, (connection, transaction) =>
	{
		var id = Guid.NewGuid().ToString("N")[..12];
		using var command = BeanCodeDatabase.Command(connection, transaction,
			"INSERT INTO SessionNote(SessionNoteID, ParentSessionID, FromSessionID, Report, CreatedAt, CreatedBy) VALUES (@id, @parent, @from, @report, @created, @from)",
			("@id", id), ("@parent", parentSessionId), ("@from", fromSessionId), ("@report", report), ("@created", BeanCodeDatabase.Text(DateTime.Now)));
		command.ExecuteNonQuery();
		return id;
	});

	/// <summary>True when a report waits for this parent.</summary>
	public int NoteCount(string parentSessionId) => BeanCodeDatabase.Read(path, connection =>
	{
		using var command = BeanCodeDatabase.Command(connection, null, "SELECT count(*) FROM SessionNote WHERE ParentSessionID = @parent", ("@parent", parentSessionId));
		return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
	});

	/// <summary>The reports that wait for a parent, oldest first, without removing them.</summary>
	public IReadOnlyList<SessionNoteRow> Notes(string parentSessionId) => BeanCodeDatabase.Read(path, connection => ReadNotes(connection, null, parentSessionId));

	/// <summary>Takes every report of a parent and deletes the rows, in one transaction: a report is given once.</summary>
	public IReadOnlyList<SessionNoteRow> TakeNotes(string parentSessionId) => BeanCodeDatabase.Write(path, (connection, transaction) =>
	{
		var notes = ReadNotes(connection, transaction, parentSessionId);
		if (notes.Count > 0)
		{
			using var delete = BeanCodeDatabase.Command(connection, transaction, "DELETE FROM SessionNote WHERE ParentSessionID = @parent", ("@parent", parentSessionId));
			delete.ExecuteNonQuery();
		}
		return notes;
	});

	/// <summary>Deletes the reports of a child that wait for its parent (the child was stopped). Returns how many.</summary>
	public int DeleteNotesFrom(string fromSessionId) => BeanCodeDatabase.Write(path, (connection, transaction) =>
	{
		using var command = BeanCodeDatabase.Command(connection, transaction, "DELETE FROM SessionNote WHERE FromSessionID = @from", ("@from", fromSessionId));
		return command.ExecuteNonQuery();
	});

	/// <summary>Deletes every report that waits for a parent. Returns how many.</summary>
	public int DeleteNotesOf(string parentSessionId) => BeanCodeDatabase.Write(path, (connection, transaction) =>
	{
		using var command = BeanCodeDatabase.Command(connection, transaction, "DELETE FROM SessionNote WHERE ParentSessionID = @parent", ("@parent", parentSessionId));
		return command.ExecuteNonQuery();
	});

	static List<SessionNoteRow> ReadNotes(SqliteConnection connection, SqliteTransaction? transaction, string parentSessionId)
	{
		using var command = BeanCodeDatabase.Command(connection, transaction,
			"SELECT SessionNoteID, ParentSessionID, FromSessionID, Report, CreatedAt FROM SessionNote WHERE ParentSessionID = @parent ORDER BY CreatedAt, rowid", ("@parent", parentSessionId));
		using var reader = command.ExecuteReader();
		var notes = new List<SessionNoteRow>();
		while (reader.Read())
			notes.Add(new SessionNoteRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3),
				BeanCodeDatabase.Date(reader.GetString(4)) ?? DateTime.Now));
		return notes;
	}

	static List<LinkedSessionInfo> Query(SqliteConnection connection, string where, params (string Name, object? Value)[] parameters)
	{
		using var command = BeanCodeDatabase.Command(connection, null, $"SELECT {Columns} FROM LinkedSession {where} ORDER BY CreatedAt, rowid", parameters);
		using var reader = command.ExecuteReader();
		var rows = new List<LinkedSessionInfo>();
		while (reader.Read())
			rows.Add(new LinkedSessionInfo(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
				StatusOf(reader.IsDBNull(4) ? null : reader.GetString(4)), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetDouble(6),
				BeanCodeDatabase.Date(reader.GetString(7)) ?? DateTime.Now, BeanCodeDatabase.Date(reader.GetValue(8))));
		return rows;
	}
}
