using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using System.Globalization;

namespace BeanCode.Sdk;

/// <summary>
/// One scheduled prompt. Exactly one of <paramref name="Cron"/> (a repeating schedule), <paramref name="At"/> (a single run) or
/// <paramref name="EverySeconds"/> (a loop with a fixed interval) says when it runs. <paramref name="Dynamic"/> marks the next run
/// of a self-paced loop: the agent chose the time with ScheduleWakeup. <paramref name="ExpiresAt"/> ends a loop on its own. <paramref name="CreatedBy"/> is the
/// session id of the client that made the job (it tells a host which linked session the job belongs to); the store fills it when it reads the job.
/// </summary>
public sealed record CronJob(string Id, string Prompt, string? Cron, DateTime? At, DateTime CreatedAt, DateTime? LastRun,
	int? EverySeconds = null, DateTime? ExpiresAt = null, bool Dynamic = false, string? CreatedBy = null)
{
	/// <summary>True for the jobs a /loop made, with a fixed interval or self-paced.</summary>
	public bool IsLoop => EverySeconds is not null || Dynamic;
}

/// <summary>
/// Scheduled prompts saved in the table CronJob of <c>beancode.db</c>. A job is recurring (a 5-field cron expression: minute hour
/// day-of-month month day-of-week), one-time ("at" a local date and time), or part of a loop (every N minutes, or self-paced).
/// Every command is one transaction, so clients sharing the file do not lose each other's writes. The job's creator and last editor are
/// the session id the client has at the moment of the write. An old <c>cron.json</c> is not read.
/// </summary>
/// <param name="path">The full path of <c>beancode.db</c>.</param>
/// <param name="sessionId">The client's current session id; it changes on Reset, Resume and Fork, so it is read at every write.</param>
public sealed class CronStore(string path, Func<string?>? sessionId = null)
{
	const string Columns = "CronJobID, Prompt, Cron, RunAt, EverySeconds, Dynamic, LastRun, ExpiresAt, CreatedAt, CreatedBy";

	public event Action? Changed;

	/// <summary>
	/// Set by a host's session manager: asked for each due job before the scheduler runs it. True means the job was handed to a linked session and the scheduler must not run it itself.
	/// </summary>
	internal Func<CronJob, bool>? Router { get; set; }

	public IReadOnlyList<CronJob> All() => BeanCodeDatabase.Read(path, connection => Query(connection, null));

	/// <summary>How long a loop lives when nothing stops it (Claude Code expires recurring tasks after 7 days too).</summary>
	public static readonly TimeSpan LoopLifetime = TimeSpan.FromDays(7);

	/// <summary>A short random id for a job or a loop.</summary>
	public static string NewId() => Guid.NewGuid().ToString("N")[..6];

	public CronJob? Find(string id) => All().FirstOrDefault(j => j.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

	/// <summary>
	/// Adds a loop that runs every <paramref name="every"/>. The host runs the first pass itself, right away, so the job starts
	/// as if it had just run and its next run is one interval from now.
	/// </summary>
	public CronJob AddLoop(string prompt, TimeSpan every, string? id = null)
	{
		var seconds = (int)Math.Ceiling(every.TotalSeconds);
		if (seconds < 60)
			throw new ArgumentException("A loop runs at most once a minute.");
		var now = DateTime.Now;
		var job = new CronJob(id ?? NewId(), prompt.Trim(), null, null, now, now, seconds, now + LoopLifetime, CreatedBy: sessionId?.Invoke());
		BeanCodeDatabase.Write(path, (connection, transaction) => Insert(connection, transaction, job));
		Changed?.Invoke();
		return job;
	}

	/// <summary>
	/// Sets the next run of a self-paced loop (ScheduleWakeup). It replaces the loop's earlier wake-up, so a loop has at most one.
	/// </summary>
	public CronJob AddWakeup(string id, string prompt, DateTime at, DateTime expiresAt)
	{
		var now = DateTime.Now;
		var job = new CronJob(id, prompt.Trim(), null, at, now, null, null, expiresAt, Dynamic: true, CreatedBy: sessionId?.Invoke());
		var saved = BeanCodeDatabase.Write(path, (connection, transaction) =>
		{
			using var find = BeanCodeDatabase.Command(connection, transaction, "SELECT CronJobID, CreatedAt, CreatedBy FROM CronJob WHERE CronJobID = @id COLLATE NOCASE", ("@id", id));
			using var reader = find.ExecuteReader();
			if (!reader.Read())
			{
				reader.Close();
				Insert(connection, transaction, job);
				return job;
			}
			var existingId = reader.GetString(0);
			var created = BeanCodeDatabase.Date(reader.GetString(1)) ?? now;
			var existingBy = reader.IsDBNull(2) ? null : reader.GetString(2);
			reader.Close();
			// A new time for an existing loop is a change of the job: the editor and the time are recorded, the creator stays.
			using var update = BeanCodeDatabase.Command(connection, transaction,
				"UPDATE CronJob SET Prompt = @prompt, Cron = NULL, RunAt = @at, EverySeconds = NULL, Dynamic = 1, LastRun = NULL, ExpiresAt = @expires, UpdatedAt = @now, UpdatedBy = @by WHERE CronJobID = @id",
				("@prompt", job.Prompt), ("@at", BeanCodeDatabase.Text(at)), ("@expires", BeanCodeDatabase.Text(expiresAt)),
				("@now", BeanCodeDatabase.Text(now)), ("@by", sessionId?.Invoke()), ("@id", existingId));
			update.ExecuteNonQuery();
			return job with { Id = existingId, CreatedAt = created, CreatedBy = existingBy };
		});
		Changed?.Invoke();
		return saved;
	}

	/// <summary>Removes the jobs whose <see cref="CronJob.ExpiresAt"/> has passed and returns them.</summary>
	public IReadOnlyList<CronJob> PurgeExpired(DateTime now)
	{
		var gone = BeanCodeDatabase.Write(path, (connection, transaction) =>
		{
			var jobs = Query(connection, transaction).Where(j => j.ExpiresAt is { } end && end <= now).ToList();
			foreach (var job in jobs)
			{
				using var delete = BeanCodeDatabase.Command(connection, transaction, "DELETE FROM CronJob WHERE CronJobID = @id", ("@id", job.Id));
				delete.ExecuteNonQuery();
			}
			return jobs;
		});
		if (gone.Count == 0)
			return [];
		Changed?.Invoke();
		return gone;
	}

	public CronJob Add(string prompt, string? cron, DateTime? at)
	{
		if (cron is null == at is null)
			throw new ArgumentException("Give either a cron expression or a one-time date and time.");
		if (cron is not null && !CronExpression.TryParse(cron, out _, out var error))
			throw new ArgumentException(error);
		if (at is { } when && when < DateTime.Now.AddSeconds(-30))
			throw new ArgumentException("That date and time is in the past.");

		var job = new CronJob(NewId(), prompt.Trim(), cron?.Trim(), at, DateTime.Now, null, CreatedBy: sessionId?.Invoke());
		BeanCodeDatabase.Write(path, (connection, transaction) => Insert(connection, transaction, job));
		Changed?.Invoke();
		return job;
	}

	public bool Remove(string id)
	{
		var removed = BeanCodeDatabase.Write(path, (connection, transaction) =>
		{
			using var delete = BeanCodeDatabase.Command(connection, transaction, "DELETE FROM CronJob WHERE CronJobID = @id COLLATE NOCASE", ("@id", id));
			return delete.ExecuteNonQuery() > 0;
		});
		if (removed)
			Changed?.Invoke();
		return removed;
	}

	/// <summary>Records a run. Only LastRun changes (not the editor columns). One-time jobs and a self-paced loop's wake-up are finished after they run.</summary>
	public void MarkRun(string id, DateTime when)
	{
		BeanCodeDatabase.Write(path, (connection, transaction) =>
		{
			using var update = BeanCodeDatabase.Command(connection, transaction, "UPDATE CronJob SET LastRun = @when WHERE CronJobID = @id COLLATE NOCASE",
				("@when", BeanCodeDatabase.Text(when)), ("@id", id));
			update.ExecuteNonQuery();
			// A loop with an interval stays.
			using var delete = BeanCodeDatabase.Command(connection, transaction, "DELETE FROM CronJob WHERE CronJobID = @id COLLATE NOCASE AND Cron IS NULL AND EverySeconds IS NULL", ("@id", id));
			return delete.ExecuteNonQuery();
		});
		Changed?.Invoke();
	}

	/// <summary>The next time the job should run after <paramref name="after"/>, or null if it never will.</summary>
	public static DateTime? NextRun(CronJob job, DateTime after)
	{
		if (job.EverySeconds is { } every)
		{
			var next = (job.LastRun ?? job.CreatedAt).AddSeconds(every);
			return next < after ? after : next;
		}
		if (job.At is { } at)
			return job.LastRun is null && at > after.AddSeconds(-1) ? at : null;
		return job.Cron is not null && CronExpression.TryParse(job.Cron, out var expression, out _)
			? expression!.NextAfter(job.LastRun is { } last && last > after ? last : after)
			: null;
	}

	/// <summary>Jobs whose next run time is at or before <paramref name="now"/>.</summary>
	public IReadOnlyList<CronJob> Due(DateTime now)
	{
		var due = new List<CronJob>();
		foreach (var job in All())
		{
			var since = job.LastRun ?? job.CreatedAt;
			if (job.EverySeconds is { } every)
			{
				if (since.AddSeconds(every) <= now)
					due.Add(job);
			}
			else if (job.At is { } at)
			{
				if (job.LastRun is null && at <= now)
					due.Add(job);
			}
			else if (job.Cron is not null && CronExpression.TryParse(job.Cron, out var expression, out _)
				&& expression!.NextAfter(since) is { } next && next <= now)
			{
				due.Add(job);
			}
		}
		return due;
	}

	int Insert(SqliteConnection connection, SqliteTransaction transaction, CronJob job)
	{
		using var insert = BeanCodeDatabase.Command(connection, transaction,
			"INSERT INTO CronJob(CronJobID, Prompt, Cron, RunAt, EverySeconds, Dynamic, LastRun, ExpiresAt, CreatedAt, CreatedBy) VALUES (@id, @prompt, @cron, @at, @every, @dynamic, @last, @expires, @created, @by)",
			("@id", job.Id), ("@prompt", job.Prompt), ("@cron", job.Cron), ("@at", BeanCodeDatabase.Text(job.At)), ("@every", job.EverySeconds),
			("@dynamic", job.Dynamic ? 1L : 0L), ("@last", BeanCodeDatabase.Text(job.LastRun)), ("@expires", BeanCodeDatabase.Text(job.ExpiresAt)),
			("@created", BeanCodeDatabase.Text(job.CreatedAt)), ("@by", job.CreatedBy));
		return insert.ExecuteNonQuery();
	}

	static List<CronJob> Query(SqliteConnection connection, SqliteTransaction? transaction)
	{
		using var command = BeanCodeDatabase.Command(connection, transaction, $"SELECT {Columns} FROM CronJob ORDER BY rowid");
		using var reader = command.ExecuteReader();
		var jobs = new List<CronJob>();
		while (reader.Read())
		{
			jobs.Add(new CronJob(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
				BeanCodeDatabase.Date(reader.GetValue(3)), BeanCodeDatabase.Date(reader.GetString(8)) ?? DateTime.Now,
				BeanCodeDatabase.Date(reader.GetValue(6)), reader.IsDBNull(4) ? null : (int)reader.GetInt64(4),
				BeanCodeDatabase.Date(reader.GetValue(7)), reader.GetInt64(5) != 0, reader.IsDBNull(9) ? null : reader.GetString(9)));
		}
		return jobs;
	}
}
