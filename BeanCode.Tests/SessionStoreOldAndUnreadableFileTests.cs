using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The first fix round made <see cref="SessionStore"/> read an older one-object <c>.json</c> session that lacks its <c>Messages</c> or <c>Tasks</c> as empty, and leave a session file that cannot be read out
/// of <see cref="SessionStore.List"/>. These tests follow such a file through every member that touches it (the list, <c>Load</c>, <c>Read</c>, <c>Archive</c>, <c>Unarchive</c>, <c>RewindTo</c>) and
/// try the kinds of unreadable entry a project folder can hold: a file with no mode, a link that leads nowhere and a folder with a session's name.
/// </summary>
public class SessionStoreOldAndUnreadableFileTests : IDisposable
{
	readonly string _folder = SessionTestData.NewFolder();
	readonly SessionStore _store;

	public SessionStoreOldAndUnreadableFileTests()
	{
		Directory.CreateDirectory(_folder);
		_store = new SessionStore(_folder);
	}

	public void Dispose()
	{
		// A file that a test took the mode from gets it back, so the folder can be removed.
		foreach (var file in Directory.EnumerateFiles(_folder).Where(file => new FileInfo(file).LinkTarget is null))
			GiveModeBack(file);
		Directory.Delete(_folder, true);
	}

	static bool CannotLock => OperatingSystem.IsWindows() || Environment.UserName == "root";

	static void TakeModeFrom(string path)
	{
		if (!OperatingSystem.IsWindows())
			File.SetUnixFileMode(path, UnixFileMode.None);
	}

	static void GiveModeBack(string path)
	{
		if (!OperatingSystem.IsWindows())
			File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
	}

	string OldFile(string id) => Path.Combine(_folder, id + ".json");

	string NewFile(string id) => Path.Combine(_folder, id + ".jsonl");

	// ---- an older one-object file that lacks parts ----

	[Theory]
	[InlineData("{}")]
	[InlineData("{\"Id\":\"old\"}")]
	[InlineData("{\"Id\":\"old\",\"Messages\":null,\"Tasks\":null}")]
	[InlineData("{\"Id\":\"old\",\"Messages\":[],\"Tasks\":null}")]
	[InlineData("{\"Id\":\"old\",\"Messages\":[null],\"Tasks\":[]}")]
	[InlineData("{\"Id\":\"old\",\"Messages\":[null,null]}")]
	[InlineData("{\"Id\":\"old\",\"Messages\":[{\"Role\":\"user\"}],\"Tasks\":[]}")]
	[InlineData("{\"Id\":\"old\",\"Messages\":[{\"Text\":\"said by nobody\"}]}")]
	[InlineData("{\"Id\":\"old\",\"Messages\":[{\"Role\":\"user\",\"Text\":\"   \"}]}")]
	public void An_old_file_with_nothing_to_replay_can_be_read_listed_archived_shown_and_cut_without_a_failure(string oldFile)
	{
		File.WriteAllText(OldFile("old"), oldFile);

		Assert.Empty(Assert.IsAssignableFrom<AgentSession>(_store.Load("old")).Messages);
		Assert.NotNull(_store.Read("old"));
		Assert.Empty(_store.List());
		Assert.Empty(_store.List(includeArchived: true));
		Assert.Null(_store.Latest());

		_store.Archive("old");
		Assert.True(File.Exists(NewFile("old")));
		Assert.False(File.Exists(OldFile("old")));
		_store.Unarchive("old");
		Assert.Empty(Assert.IsAssignableFrom<AgentSession>(_store.Load("old")).Messages);
		Assert.Throws<ArgumentOutOfRangeException>(() => _store.RewindTo("old", 0));
	}

	[Fact]
	public void An_old_file_with_an_empty_entry_between_two_messages_reads_the_two_and_keeps_them_through_archive_and_a_cut()
	{
		File.WriteAllText(OldFile("old"), """{"Id":"old","Saved":"2026-11-23T09:00:00+00:00","Messages":[{"Role":"user","Text":"hi"},null,{"Role":"assistant","Text":"hello"}],"Tasks":null}""");

		Assert.Equal(["hi", "hello"], SessionTestData.Texts(_store.Load("old")!));
		Assert.Equal(2, Assert.Single(_store.List()).Messages);

		_store.Archive("old");

		Assert.Empty(_store.List());
		var archived = Assert.Single(_store.List(includeArchived: true));
		Assert.True(archived.Archived);
		Assert.Equal(2, archived.Messages);
		Assert.Equal(["hi", "hello"], SessionTestData.Texts(_store.Load("old")!));

		Assert.Equal(1, _store.RewindTo("old", 0));
		Assert.Empty(SessionTestData.Texts(_store.Load("old")!));
	}

	[Fact]
	public void An_old_file_whose_messages_lack_a_role_or_a_text_gives_only_the_messages_that_have_both()
	{
		File.WriteAllText(OldFile("old"), """{"Id":"old","Messages":[{"Text":"no role"},{"Role":"user"},{"Role":"user","Text":"hi"},{"Role":"assistant","Text":"ok"}]}""");

		var session = _store.Load("old")!;

		Assert.Equal(["user: hi", "assistant: ok"], session.Messages.Select(m => m.Role + ": " + m.Text));
		Assert.Equal(2, Assert.Single(_store.List()).Messages);
	}

	[Fact]
	public void An_old_file_with_an_empty_entry_in_its_plan_is_still_read_and_listed()
	{
		File.WriteAllText(OldFile("old"), """{"Id":"old","Messages":[{"Role":"user","Text":"hi"},{"Role":"assistant","Text":"ok"}],"Tasks":[null]}""");

		Assert.Equal(["hi", "ok"], SessionTestData.Texts(_store.Load("old")!));
		Assert.Single(_store.List());
		Assert.NotNull(_store.Read("old"));
	}

	[Fact]
	public void An_old_file_that_has_a_new_file_beside_it_lists_once_and_the_new_one_counts()
	{
		SessionTestData.Exchanges(_store, "both", 1);
		File.WriteAllText(OldFile("both"), """{"Id":"both","Messages":[{"Role":"user","Text":"from the old file"}]}""");

		var listed = Assert.Single(_store.List());

		Assert.Equal(2, listed.Messages);
		Assert.Equal(["question 0", "answer 0"], SessionTestData.Texts(_store.Load("both")!));
	}

	// ---- a file that cannot be read ----

	[Fact]
	public void An_unreadable_session_is_left_out_of_every_list_and_latest_goes_to_the_newest_one_that_can_be_read()
	{
		if (CannotLock)
			return;

		SessionTestData.Exchanges(_store, "good-a", 1);
		SessionTestData.Exchanges(_store, "good-b", 1, firstMinute: 10);
		SessionTestData.Exchanges(_store, "locked-new", 1, firstMinute: 100);
		File.WriteAllText(OldFile("locked-old"), """{"Id":"locked-old","Messages":[{"Role":"user","Text":"hi"}]}""");
		TakeModeFrom(NewFile("locked-new"));
		TakeModeFrom(OldFile("locked-old"));

		Assert.Equal(["good-b", "good-a"], _store.List().Select(s => s.Id));
		Assert.Equal(["good-b", "good-a"], _store.List(includeArchived: true).Select(s => s.Id));
		Assert.Equal("good-b", _store.Latest());
	}

	[Fact]
	public void When_every_file_of_the_folder_is_unreadable_the_list_is_empty_and_there_is_no_latest()
	{
		if (CannotLock)
			return;

		SessionTestData.Exchanges(_store, "one", 1);
		SessionTestData.Exchanges(_store, "two", 1, firstMinute: 10);
		TakeModeFrom(NewFile("one"));
		TakeModeFrom(NewFile("two"));

		Assert.Empty(_store.List());
		Assert.Null(_store.Latest());
	}

	[Fact]
	public void A_link_that_leads_nowhere_and_a_folder_with_a_session_s_name_are_left_out_of_the_list()
	{
		if (OperatingSystem.IsWindows())
			return;

		SessionTestData.Exchanges(_store, "good", 1);
		File.CreateSymbolicLink(NewFile("dead"), Path.Combine(_folder, "nowhere.jsonl"));
		Directory.CreateDirectory(NewFile("trap"));

		Assert.Equal(["good"], _store.List().Select(s => s.Id));
		Assert.Equal("good", _store.Latest());
		Assert.Null(_store.Load("trap"));
	}

	[Fact]
	public void A_link_to_a_session_file_elsewhere_is_read_like_the_file_itself()
	{
		if (OperatingSystem.IsWindows())
			return;

		var elsewhere = SessionTestData.NewFolder();
		try
		{
			Directory.CreateDirectory(elsewhere);
			SessionTestData.Exchanges(new SessionStore(elsewhere), "real", 1);
			File.CreateSymbolicLink(NewFile("linked"), Path.Combine(elsewhere, "real.jsonl"));

			Assert.Equal(["question 0", "answer 0"], SessionTestData.Texts(_store.Load("linked")!));
			Assert.Equal(["linked"], _store.List().Select(s => s.Id));
		}
		finally
		{
			Directory.Delete(elsewhere, true);
		}
	}

	[Fact]
	public void Archiving_or_cutting_an_unreadable_session_fails_and_leaves_the_file_as_it_was()
	{
		if (CannotLock)
			return;

		SessionTestData.Exchanges(_store, "locked", 2);
		var before = File.ReadAllBytes(NewFile("locked"));
		TakeModeFrom(NewFile("locked"));

		Assert.ThrowsAny<Exception>(() => _store.Archive("locked"));
		Assert.ThrowsAny<Exception>(() => _store.RewindTo("locked", 1));

		GiveModeBack(NewFile("locked"));
		Assert.Equal(before, File.ReadAllBytes(NewFile("locked")));
	}
}
