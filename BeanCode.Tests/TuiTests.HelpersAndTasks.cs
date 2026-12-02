using BeanCode.Cli;
using BeanCode.Cli.Tui;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

public partial class TuiTests
{
	// ---------------------------------------------------------------- the pinned list and the helper blocks

	[Fact]
	public async Task The_task_list_is_pinned_without_pressing_a_key_and_Ctrl_T_hides_it()
	{
		var chat = new ScriptedChat(
			() => Call("t1", "TaskCreate", new { text = "Alpha step" }),
			() => Call("t2", "TaskCreate", new { text = "Beta step" }),
			() => Call("t3", "TaskCreate", new { text = "Gamma step" }),
			() => Text("Planned."));
		var (run, terminal, folder) = Start(chat);
		try
		{
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("plan it");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Planned.");

			Assert.Contains("☐ Gamma step", terminal.Output);

			terminal.Press(KeyKind.CtrlT);
			terminal.Press(KeyKind.CtrlD);
			Assert.Equal(CliExitCodes.Completed, await run.WaitAsync(TimeSpan.FromSeconds(30)));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	static HelperInfo Helper(HelperState state, int tools = 0, string? current = null, string? summary = null) =>
		new("agent-2", "Explore", "Find the callers of Parse", state, tools, DateTimeOffset.Now.AddSeconds(-75), state == HelperState.Running ? null : DateTimeOffset.Now,
			current, summary, [.. Enumerable.Range(1, tools).Select(i => $"Read(file{i}.cs)")]);

	[Fact]
	public void A_running_helper_has_its_own_block_with_its_task_tool_count_and_time()
	{
		var lines = HelperBlocks.RunningLines(Helper(HelperState.Running, 3, "Reading file3.cs"), detail: false, width: 100);
		var text = string.Join("\n", lines);

		Assert.Contains("agent-2", text);
		Assert.Contains("Explore", text);
		Assert.Contains("Find the callers of Parse", text);
		Assert.Contains("Reading file3.cs", text);
		Assert.Contains("3 tools", text);
		Assert.Contains("1m 1", text);
		Assert.DoesNotContain("file1.cs", text);
		Assert.Contains("file1.cs", string.Join("\n", HelperBlocks.RunningLines(Helper(HelperState.Running, 3), detail: true, width: 100)));
	}

	[Fact]
	public void A_finished_helper_collapses_to_one_or_two_lines_and_Ctrl_O_shows_everything()
	{
		var done = Helper(HelperState.Done, 2, summary: "Parse is called from two places.\nSecond line of detail.");

		var collapsed = HelperBlocks.FinishedLines(done, detail: false, width: 100);
		var full = HelperBlocks.FinishedLines(done, detail: true, width: 100);

		Assert.Equal(2, collapsed.Count);
		Assert.Contains("done", collapsed[0]);
		Assert.Contains("2 tools", collapsed[0]);
		Assert.Contains("Parse is called from two places.", collapsed[1]);
		Assert.DoesNotContain("Second line", string.Join("\n", collapsed));
		var text = string.Join("\n", full);
		Assert.Contains("Second line of detail.", text);
		Assert.Contains("Read(file2.cs)", text);
		Assert.Contains("Task:", text);
	}

	[Fact]
	public void Blocks_are_kept_apart_per_helper_and_a_finish_is_reported_once_per_run()
	{
		var blocks = new HelperBlocks();
		Assert.False(blocks.Update(Helper(HelperState.Running)));
		Assert.False(blocks.Update(new HelperInfo("agent-3", "Plan", "Other", HelperState.Running, 0, DateTimeOffset.Now, null, null, null, [])));
		Assert.Equal(["agent-2", "agent-3"], blocks.Running.Select(h => h.Id));

		Assert.True(blocks.Update(Helper(HelperState.Done, 1, summary: "ok")));
		Assert.False(blocks.Update(Helper(HelperState.Done, 1, summary: "ok")));
		Assert.Equal(["agent-3"], blocks.Running.Select(h => h.Id));
		Assert.False(blocks.Update(Helper(HelperState.Running)));
		Assert.True(blocks.Update(Helper(HelperState.Done, 2, summary: "again")));
	}
}
