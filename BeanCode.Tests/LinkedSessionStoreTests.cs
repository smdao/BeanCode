using BeanCode.Sdk;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The tables LinkedSession and SessionNote: rows, reports that are given once, restart and a changed session id.</summary>
public class LinkedSessionStoreTests : IDisposable
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-linked-store-test-" + Guid.NewGuid().ToString("N"));

	string DbPath => Path.Combine(_folder, "beancode.db");

	public LinkedSessionStoreTests() => Directory.CreateDirectory(_folder);

	public void Dispose() => Directory.Delete(_folder, true);

	static LinkedSessionInfo Row(string id, string parent, string name, SessionStatus status = SessionStatus.Running) =>
		new(id, parent, name, null, status, null, null, DateTime.Now, null);

	[Fact]
	public void A_row_is_saved_changed_and_found()
	{
		var store = new LinkedSessionStore(DbPath);
		store.Insert(Row("c1", "p1", "docs"), "p1");
		store.Update("c1", SessionStatus.Idle, "all done", 0.25, "c1");

		var found = store.Find("c1")!;

		Assert.Equal(("p1", "docs", SessionStatus.Idle, "all done", 0.25), (found.ParentSessionId, found.Name, found.Status, found.LastReport, found.Cost));
		Assert.Single(store.Children("p1"));
		Assert.Empty(store.Children("other"));
		// A null report or cost keeps the saved one.
		store.Update("c1", SessionStatus.Stopped, null, null, "c1");
		Assert.Equal(("all done", 0.25), (store.Find("c1")!.LastReport, store.Find("c1")!.Cost));
	}

	[Fact]
	public void The_total_cost_adds_the_children_of_one_parent()
	{
		var store = new LinkedSessionStore(DbPath);
		store.Insert(Row("c1", "p1", "a"), null);
		store.Insert(Row("c2", "p1", "b"), null);
		store.Insert(Row("c3", "p2", "c"), null);
		store.Update("c1", SessionStatus.Idle, null, 0.5, null);
		store.Update("c2", SessionStatus.Idle, null, 0.25, null);
		store.Update("c3", SessionStatus.Idle, null, 9, null);

		Assert.Equal(0.75, store.TotalCost("p1"));
		Assert.Equal(0, store.TotalCost("nobody"));
	}

	[Fact]
	public void Reports_are_taken_once_oldest_first_and_the_rows_are_deleted()
	{
		var store = new LinkedSessionStore(DbPath);
		store.AddNote("p1", "c1", "first");
		store.AddNote("p1", "c2", "second");
		store.AddNote("p2", "c3", "other parent");

		Assert.Equal(2, store.NoteCount("p1"));
		Assert.Equal(["first", "second"], store.TakeNotes("p1").Select(n => n.Report));
		Assert.Empty(store.TakeNotes("p1"));
		Assert.Equal(1, store.NoteCount("p2"));
	}

	[Fact]
	public void The_creator_of_a_report_is_the_child_and_it_is_never_edited()
	{
		var store = new LinkedSessionStore(DbPath);
		store.AddNote("p1", "c1", "report");

		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
		connection.Open();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT CreatedBy, UpdatedAt, UpdatedBy FROM SessionNote";
		using var reader = command.ExecuteReader();
		Assert.True(reader.Read());
		Assert.Equal("c1", reader.GetString(0));
		Assert.True(reader.IsDBNull(1));
		Assert.True(reader.IsDBNull(2));
	}

	[Fact]
	public void Reports_of_a_stopped_child_or_of_a_closed_parent_are_deleted()
	{
		var store = new LinkedSessionStore(DbPath);
		store.AddNote("p1", "c1", "a");
		store.AddNote("p1", "c2", "b");
		store.AddNote("p9", "c3", "c");

		Assert.Equal(1, store.DeleteNotesFrom("c1"));
		Assert.Equal(1, store.DeleteNotesOf("p1"));
		Assert.Equal(1, store.NoteCount("p9"));
	}

	[Fact]
	public void A_restart_turns_running_queued_and_waiting_rows_into_stopped()
	{
		var store = new LinkedSessionStore(DbPath);
		store.Insert(Row("c1", "p1", "a", SessionStatus.Running), null);
		store.Insert(Row("c2", "p1", "b", SessionStatus.Queued), null);
		store.Insert(Row("c3", "p1", "c", SessionStatus.WaitingUser), null);
		store.Insert(Row("c4", "p1", "d", SessionStatus.Idle), null);
		store.Insert(Row("c5", "p1", "e", SessionStatus.Failed), null);

		Assert.Equal(3, store.StopRunningOnStartup());

		Assert.Equal([SessionStatus.Stopped, SessionStatus.Stopped, SessionStatus.Stopped, SessionStatus.Idle, SessionStatus.Failed], store.Children("p1").Select(c => c.Status));
	}

	[Fact]
	public void A_new_session_id_is_followed_in_every_table()
	{
		var store = new LinkedSessionStore(DbPath);
		var cron = new CronStore(DbPath, () => "p1");
		var job = cron.Add("later", "* * * * *", null);
		store.Insert(Row("c1", "p1", "docs"), "p1");
		store.AddNote("p1", "c1", "report");
		store.Insert(Row("p1", "root", "middle"), null);

		store.Rename("p1", "p2");
		store.Rename("c1", "c2");

		Assert.Equal("p2", store.Find("c2")!.ParentSessionId);
		Assert.Null(store.Find("c1"));
		Assert.Equal(["c2"], store.TakeNotes("p2").Select(n => n.FromSessionId));
		Assert.Equal("p2", cron.Find(job.Id)!.CreatedBy);
		Assert.NotNull(store.Find("p2"));
	}
}
