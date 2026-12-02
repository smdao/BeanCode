using BeanCode.Sdk;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The scheduled jobs live in the table CronJob of beancode.db: the old behaviour, who created and changed a job, and many clients writing at once.</summary>
public class CronStoreSqlTests : IDisposable
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-cron-sql-test-" + Guid.NewGuid().ToString("N"));

	string DbPath => Path.Combine(_folder, "beancode.db");

	public CronStoreSqlTests() => Directory.CreateDirectory(_folder);

	public void Dispose() => Directory.Delete(_folder, true);

	CronStore Store(Func<string?>? sessionId = null) => new(DbPath, sessionId);

	/// <summary>One column of one job, read straight from the file.</summary>
	object? Column(string id, string column)
	{
		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
		connection.Open();
		using var command = connection.CreateCommand();
		command.CommandText = $"SELECT {column} FROM CronJob WHERE CronJobID = @id";
		command.Parameters.AddWithValue("@id", id);
		var value = command.ExecuteScalar();
		return value is DBNull ? null : value;
	}

	[Fact]
	public void A_job_is_added_found_and_removed()
	{
		var store = Store();
		var job = store.Add("check the build", "0 9 * * 1-5", null);
		var one = store.Add("once", null, DateTime.Now.AddHours(1));

		Assert.Equal(2, store.All().Count);
		Assert.Equal("check the build", store.Find(job.Id.ToUpperInvariant())!.Prompt);
		Assert.Equal("0 9 * * 1-5", store.Find(job.Id)!.Cron);
		Assert.NotNull(store.Find(one.Id)!.At);
		Assert.True(store.Remove(job.Id));
		Assert.False(store.Remove(job.Id));
		Assert.Single(store.All());
	}

	[Fact]
	public void A_bad_job_is_refused_as_before()
	{
		var store = Store();
		Assert.Throws<ArgumentException>(() => store.Add("x", null, null));
		Assert.Throws<ArgumentException>(() => store.Add("x", "not a cron", null));
		Assert.Throws<ArgumentException>(() => store.Add("x", null, DateTime.Now.AddHours(-1)));
		Assert.Throws<ArgumentException>(() => store.AddLoop("x", TimeSpan.FromSeconds(10)));
	}

	[Fact]
	public void Dates_survive_the_round_trip()
	{
		var store = Store();
		var at = DateTime.Now.AddHours(3);
		var job = store.Add("later", null, at);

		var loaded = store.Find(job.Id)!;

		Assert.Equal(at, loaded.At);
		Assert.Equal(job.CreatedAt, loaded.CreatedAt);
	}

	[Fact]
	public void A_job_is_due_after_its_time_and_a_one_time_job_is_deleted_after_its_run()
	{
		var store = Store();
		var job = store.Add("soon", null, DateTime.Now.AddMinutes(5));

		Assert.Empty(store.Due(DateTime.Now));
		Assert.Single(store.Due(DateTime.Now.AddMinutes(6)));
		store.MarkRun(job.Id, DateTime.Now.AddMinutes(6));

		Assert.Empty(store.All());
	}

	[Fact]
	public void A_loop_stays_after_a_run_and_next_run_is_one_interval_later()
	{
		var store = Store();
		var loop = store.AddLoop("poll", TimeSpan.FromMinutes(10));

		Assert.True(loop.IsLoop);
		Assert.Empty(store.Due(DateTime.Now.AddMinutes(9)));
		Assert.Single(store.Due(DateTime.Now.AddMinutes(11)));
		var when = DateTime.Now.AddMinutes(11);
		store.MarkRun(loop.Id, when);

		var after = store.Find(loop.Id)!;
		Assert.Equal(when, after.LastRun);
		Assert.Equal(when.AddMinutes(10), CronStore.NextRun(after, when));
		Assert.Equal(600, after.EverySeconds);
		Assert.NotNull(after.ExpiresAt);
	}

	[Fact]
	public void A_wakeup_replaces_the_earlier_one_of_its_loop()
	{
		var store = Store();
		var first = store.AddWakeup("lp1234", "check", DateTime.Now.AddMinutes(5), DateTime.Now.AddDays(1));
		var second = store.AddWakeup("lp1234", "check again", DateTime.Now.AddMinutes(9), DateTime.Now.AddDays(1));

		var jobs = store.All();
		Assert.Single(jobs);
		Assert.True(jobs[0].Dynamic);
		Assert.Equal("check again", jobs[0].Prompt);
		Assert.Equal(first.Id, second.Id);
		store.MarkRun("lp1234", DateTime.Now);
		Assert.Empty(store.All());
	}

	[Fact]
	public void Expired_loops_are_purged()
	{
		var store = Store();
		store.AddLoop("poll", TimeSpan.FromMinutes(5), "aaaaaa");
		store.AddWakeup("bbbbbb", "x", DateTime.Now.AddMinutes(1), DateTime.Now.AddMinutes(2));

		var gone = store.PurgeExpired(DateTime.Now.AddMinutes(3));

		Assert.Equal(["bbbbbb"], gone.Select(j => j.Id));
		Assert.Equal(["aaaaaa"], store.All().Select(j => j.Id));
		Assert.Empty(store.PurgeExpired(DateTime.Now.AddMinutes(3)));
	}

	[Fact]
	public void Changed_is_raised_by_each_write()
	{
		var store = Store();
		var count = 0;
		store.Changed += () => count++;

		var job = store.Add("x", "* * * * *", null);
		store.MarkRun(job.Id, DateTime.Now);
		store.Remove(job.Id);

		Assert.Equal(3, count);
	}

	[Fact]
	public void The_creator_and_the_editor_are_the_session_id_at_the_time_of_the_write()
	{
		var session = "session-one";
		var store = Store(() => session);

		var job = store.AddLoop("poll", TimeSpan.FromMinutes(5), "lp0001");
		session = "session-two";
		var other = store.Add("later", "0 9 * * *", null);
		store.MarkRun(job.Id, DateTime.Now);
		session = "session-three";
		store.AddWakeup("lp0002", "w", DateTime.Now.AddMinutes(1), DateTime.Now.AddDays(1));
		session = "session-four";
		store.AddWakeup("lp0002", "w2", DateTime.Now.AddMinutes(2), DateTime.Now.AddDays(1));

		Assert.Equal("session-one", Column(job.Id, "CreatedBy"));
		Assert.Equal("session-two", Column(other.Id, "CreatedBy"));
		// A run only writes LastRun: the editor columns stay empty.
		Assert.Null(Column(job.Id, "UpdatedBy"));
		Assert.Null(Column(job.Id, "UpdatedAt"));
		Assert.NotNull(Column(job.Id, "LastRun"));
		// A new time for a wake-up is a change.
		Assert.Equal("session-three", Column("lp0002", "CreatedBy"));
		Assert.Equal("session-four", Column("lp0002", "UpdatedBy"));
		Assert.NotNull(Column("lp0002", "UpdatedAt"));
	}

	[Fact]
	public async Task The_session_id_of_a_client_is_followed_after_a_reset()
	{
		await using var client = new AgentClient(new AgentClientOptions { DataPath = _folder, WorkspacePath = Path.Combine(_folder, "w") });
		var first = client.Cron.Add("one", "* * * * *", null);
		client.Reset();
		var second = client.Cron.Add("two", "* * * * *", null);

		Assert.NotEqual(Column(first.Id, "CreatedBy"), Column(second.Id, "CreatedBy"));
		Assert.Equal(client.SessionId, Column(second.Id, "CreatedBy"));
	}

	[Fact]
	public void An_old_cron_json_is_neither_read_nor_changed()
	{
		var old = Path.Combine(_folder, "cron.json");
		const string content = """[{"Id":"old001","Prompt":"old","Cron":"* * * * *","At":null,"CreatedAt":"2026-01-01T00:00:00","LastRun":null}]""";
		File.WriteAllText(old, content);
		var store = Store();

		Assert.Empty(store.All());
		store.Add("new", "* * * * *", null);

		Assert.Equal(content, File.ReadAllText(old));
		Assert.Single(store.All());
	}

	[Fact]
	public void The_three_tables_exist_with_their_columns()
	{
		Store().All();
		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
		connection.Open();
		string[] Columns(string table)
		{
			using var command = connection.CreateCommand();
			command.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
			using var reader = command.ExecuteReader();
			var names = new List<string>();
			while (reader.Read())
				names.Add(reader.GetString(0));
			return [.. names];
		}

		Assert.Equal(["CronJobID", "Prompt", "Cron", "RunAt", "EverySeconds", "Dynamic", "LastRun", "ExpiresAt", "CreatedAt", "CreatedBy", "UpdatedAt", "UpdatedBy"], Columns("CronJob"));
		Assert.Contains("Cost", Columns("LinkedSession"));
		Assert.Contains("LastReport", Columns("LinkedSession"));
		Assert.Contains("FromSessionID", Columns("SessionNote"));
	}

	[Fact]
	public async Task Eight_clients_adding_in_parallel_lose_no_job()
	{
		var stores = Enumerable.Range(0, 8).Select(_ => Store()).ToArray();

		await Task.WhenAll(stores.Select((store, index) => Task.Run(() =>
		{
			for (var i = 0; i < 50; i++)
				store.Add($"client {index} job {i}", "* * * * *", null);
		})));

		var all = Store().All();
		Assert.Equal(400, all.Count);
		Assert.Equal(400, all.Select(j => j.Id).Distinct().Count());
		Assert.Equal(400, all.Select(j => j.Prompt).Distinct().Count());
	}

	[Fact]
	public async Task Removing_and_marking_runs_while_others_add_loses_nothing()
	{
		var seed = Store();
		var doomed = Enumerable.Range(0, 40).Select(i => seed.Add($"doomed {i}", "* * * * *", null).Id).ToList();
		var marked = Enumerable.Range(0, 40).Select(i => seed.AddLoop($"marked {i}", TimeSpan.FromMinutes(5)).Id).ToList();
		var stores = Enumerable.Range(0, 4).Select(_ => Store()).ToArray();

		await Task.WhenAll(
			Task.Run(() => doomed.ForEach(id => Assert.True(stores[0].Remove(id)))),
			Task.Run(() => marked.ForEach(id => stores[1].MarkRun(id, DateTime.Now))),
			Task.Run(() => { for (var i = 0; i < 60; i++) stores[2].Add($"added a {i}", "* * * * *", null); }),
			Task.Run(() => { for (var i = 0; i < 60; i++) stores[3].Add($"added b {i}", "* * * * *", null); }));

		var all = Store().All();
		Assert.Equal(40 + 120, all.Count);
		Assert.DoesNotContain(all, j => doomed.Contains(j.Id));
		Assert.All(all.Where(j => marked.Contains(j.Id)), j => Assert.NotNull(j.LastRun));
	}

	[Fact]
	public void Two_instances_on_one_file_see_each_other()
	{
		var a = Store();
		var b = Store();

		var job = a.Add("from a", "* * * * *", null);
		Assert.Equal(job.Id, b.Find(job.Id)!.Id);
		Assert.True(b.Remove(job.Id));
		Assert.Empty(a.All());
	}

	[Fact]
	public void A_file_that_is_not_a_database_is_reported_and_kept()
	{
		File.WriteAllText(DbPath, "this is not a database, only some text that is long enough to be read as a bad header");

		Assert.Throws<IOException>(() => Store().Add("x", "* * * * *", null));

		Assert.StartsWith("this is not", File.ReadAllText(DbPath));
	}
}
