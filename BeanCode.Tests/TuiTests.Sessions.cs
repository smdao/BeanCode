using BeanCode.Cli;
using BeanCode.Cli.Tui;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

public partial class TuiTests
{
	// ---------------------------------------------------------------- linked sessions

	static LinkedSessionInfo Linked(SessionStatus status, string? report = null, double? cost = null) =>
		new("c1", "p1", "docs", "Read the docs", status, report, cost, DateTime.Now.AddMinutes(-2), null);

	[Fact]
	public void A_session_that_is_working_has_a_block_with_its_name_and_where_it_is()
	{
		var working = string.Join("\n", SessionBlocks.LiveLines(Linked(SessionStatus.Running), 100));
		var report = string.Join("\n", SessionBlocks.LiveLines(Linked(SessionStatus.Running, "Found 3 files.\nMore text."), 100));
		var waiting = string.Join("\n", SessionBlocks.LiveLines(Linked(SessionStatus.WaitingUser), 100));
		var queued = string.Join("\n", SessionBlocks.LiveLines(Linked(SessionStatus.Queued), 100));

		Assert.Contains("docs", working);
		Assert.Contains("Read the docs", working);
		Assert.Contains("Working…", working);
		Assert.Contains("Found 3 files.", report);
		Assert.DoesNotContain("More text.", report);
		Assert.Contains("Waiting for you", waiting);
		Assert.Contains("Waiting for a free place", queued);
	}

	[Fact]
	public void A_session_that_ended_shrinks_to_a_line_with_its_status_cost_and_report()
	{
		var done = string.Join("\n", SessionBlocks.FinishedLines(Linked(SessionStatus.Idle, "All good.", 0.0123), 100));
		var failed = string.Join("\n", SessionBlocks.FinishedLines(Linked(SessionStatus.Failed, "Error: boom"), 100));
		var stopped = string.Join("\n", SessionBlocks.FinishedLines(Linked(SessionStatus.Stopped), 100));

		Assert.Contains("docs", done);
		Assert.Contains("— done, $0.0123", done);
		Assert.Contains("All good.", done);
		Assert.Contains("failed", failed);
		Assert.Contains("Error: boom", failed);
		Assert.Contains("stopped", stopped);
	}

	[Fact]
	public void The_blocks_tell_when_a_session_ended_and_keep_only_the_working_ones_live()
	{
		var blocks = new SessionBlocks();

		Assert.False(blocks.Update(Linked(SessionStatus.Queued)));
		Assert.False(blocks.Update(Linked(SessionStatus.Running, "half")));
		Assert.Single(blocks.Live);
		Assert.True(blocks.Update(Linked(SessionStatus.Idle, "done")));
		Assert.Empty(blocks.Live);
		// The same state again is not a second end; a new turn and its end are.
		Assert.False(blocks.Update(Linked(SessionStatus.Idle, "done")));
		Assert.False(blocks.Update(Linked(SessionStatus.Running)));
		Assert.True(blocks.Update(Linked(SessionStatus.Failed, "Error")));
	}

	static IList<AIContent> SessionReply(List<ChatMessage> messages, string[]? tools = null)
	{
		var all = string.Concat(messages.SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text));
		if (RoutedChat.ChildName(messages) is { } child)
			return tools is { Length: > 0 } && !RoutedChat.AfterTool(messages) ? Call("e1", tools[0], new { file_path = "a.txt", old_string = "old", new_string = "new" }) : Text("report of " + child);
		if (all.Contains("<child-session-note", StringComparison.Ordinal))
			return Text("Parent got the report.");
		return RoutedChat.AfterTool(messages) ? Text("Started it.") : Call("s1", "StartSession", new { name = "docs", prompt = "Read the docs", title = "Read the docs", allow_edits = tools is { Length: > 0 } });
	}

	[Fact]
	public async Task A_session_started_by_the_model_shows_its_block_ends_as_a_line_and_wakes_the_idle_model_with_its_report()
	{
		var chat = new RoutedChat((messages, _, _) => Task.FromResult(SessionReply(messages)));
		var (run, terminal, folder) = Start(chat);
		try
		{
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("go");
			terminal.Press(KeyKind.Enter);

			await WaitFor(terminal, "Parent got the report.");
			Assert.Contains("docs — done", terminal.Output);
			Assert.Contains("report of docs", terminal.Output);
			terminal.Press(KeyKind.CtrlD);
			Assert.Equal(CliExitCodes.Completed, await run.WaitAsync(TimeSpan.FromSeconds(30)));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task An_approval_asked_by_a_session_says_whose_request_it_is_and_the_block_waits_for_you()
	{
		var chat = new RoutedChat((messages, _, _) => Task.FromResult(SessionReply(messages, ["Edit"])));
		var (run, terminal, folder) = Start(chat);
		try
		{
			await WaitFor(terminal, "for shortcuts");
			File.WriteAllText(Path.Combine(folder, "a.txt"), "old text");
			terminal.Type("go");
			terminal.Press(KeyKind.Enter);

			// Decision 14: StartSession with allow_edits asks first (the parent's own request, so no name in brackets).
			await WaitFor(terminal, "Do you want to proceed?");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "[docs] wants to run Edit");
			await WaitFor(terminal, "Waiting for you");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Parent got the report.");
			Assert.Equal("new text", File.ReadAllText(Path.Combine(folder, "a.txt")));
			terminal.Press(KeyKind.CtrlD);
			Assert.Equal(CliExitCodes.Completed, await run.WaitAsync(TimeSpan.FromSeconds(30)));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}
}
