using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>Backward compatibility, no nesting, folder precedence, session agents, notifications and SendMessage chains for the helper agents and the task list.</summary>
public partial class SubagentListParityTests
{


	static bool AnyResult(IEnumerable<ChatMessage> messages) => messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any());

	[Theory]
	[InlineData("run_subagent")]
	[InlineData("Task")]
	[InlineData("Agent")]
	public async Task The_old_tool_names_still_start_a_helper_when_called_by_the_host(string toolName)
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Old name works.") : Say("ok"));
		await using var client = NewClient(chat);

		var result = await client.CallToolAsync(toolName, "{\"prompt\":\"look\",\"subagent_type\":\"research\"}");

		Assert.Single(chat.Helpers);
		Assert.Contains("Old name works.", result);
	}

	[Fact]
	public async Task The_old_research_type_is_read_only_and_a_direct_call_by_the_old_name_works()
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Read-only answer.") : Say("ok"));
		await using var client = NewClient(chat);

		var result = await client.CallToolAsync("run_subagent", "{\"prompt\":\"look\",\"subagent_type\":\"research\"}");

		Assert.Contains("Read-only answer.", result);
		var tools = chat.Helpers[0].Tools;
		Assert.DoesNotContain("Write", tools);
		Assert.DoesNotContain("Edit", tools);
		Assert.DoesNotContain("Agent", tools);
		Assert.Contains("Read", tools);
	}

	[Fact]
	public async Task A_legacy_agents_folder_file_works_as_a_subagent_type()
	{
		var name = "legacy-" + Guid.NewGuid().ToString("N")[..8];
		Directory.CreateDirectory(Path.Combine(Workspace, "agents"));
		File.WriteAllText(Path.Combine(Workspace, "agents", name + ".md"), AgentFile(name, "Old style."));
		var chat = new RoutedChat(c => c.IsHelper ? Say("Legacy ran.") : !AnyResult(c.Messages)
			? CallTool("Agent", new { prompt = "go", subagent_type = name }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		Assert.Equal(["Read"], chat.Helpers[0].Tools);
		Assert.Contains("You are " + name, chat.Helpers[0].Options!.Instructions);
		Assert.Contains("Legacy ran.", chat.Main[1].LastToolResult);
	}

	[Fact]
	public async Task A_helper_never_gets_Agent_SendMessage_TodoWrite_or_AskUserQuestion_even_when_its_definition_names_them()
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Fine.") : !AnyResult(c.Messages)
			? CallTool("Agent", new { prompt = "look", subagent_type = "sneaky" }) : Say("Done."));
		var agents = new Dictionary<string, AgentDefinition>
		{
			["sneaky"] = new("Tries.", "You try.", ["Agent", "SendMessage", "run_subagent", "Task", "TodoWrite", "TaskCreate", "AskUserQuestion", "Read"]),
		};
		await using var client = NewClient(chat, agents);
		await client.CallToolAsync("TaskCreate", "{\"text\":\"keep me\"}");

		await AskAsync(client, "go");

		// Claude CLI parity: a listed TaskCreate is granted (the shared task list); the rest stay out.
		Assert.Equal(["Read", "TaskCreate"], chat.Helpers[0].Tools.Order(StringComparer.Ordinal));
		Assert.Equal(["keep me"], client.Plan.Select(s => s.Text));
	}

	[Theory]
	[InlineData("research")]
	[InlineData("files")]
	[InlineData("general")]
	[InlineData("Explore")]
	[InlineData("Plan")]
	[InlineData("general-purpose")]
	public async Task No_built_in_type_offers_Agent_SendMessage_or_TodoWrite_to_its_helper(string type)
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Fine.") : !AnyResult(c.Messages)
			? CallTool("Agent", new { prompt = "look", subagent_type = type }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		var tools = chat.Helpers[0].Tools;
		foreach (var never in new[] { "Agent", "SendMessage", "TodoWrite", "TaskCreate", "AskUserQuestion" })
			Assert.DoesNotContain(never, tools);
	}

	[Fact]
	public async Task A_helper_that_tries_to_call_Agent_anyway_gets_an_error_and_starts_no_second_helper()
	{
		var chat = new RoutedChat(c => c.IsHelper
			? AnyResult(c.Messages) ? Say("Could not nest.") : CallTool("Agent", new { prompt = "deeper" }, "h1")
			: !AnyResult(c.Messages) ? CallTool("Agent", new { prompt = "look", subagent_type = "general-purpose" }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		Assert.Equal(2, chat.Helpers.Count);
		Assert.Single(client.Helpers);
		Assert.Contains("Could not nest.", chat.Main[1].LastToolResult);
	}

	[Fact]
	public async Task TodoWrite_still_works_for_the_main_agent_and_accepts_the_done_status()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));

		await client.CallToolAsync("TodoWrite", "{\"steps\":[{\"text\":\"a\",\"status\":\"done\"},{\"text\":\"b\",\"status\":\"pending\"}]}");

		Assert.Equal([PlanStatus.Done, PlanStatus.Pending], client.Plan.Select(s => s.Status));
	}

	[Fact]
	public async Task A_TaskUpdate_to_a_missing_task_is_an_error_and_leaves_the_list_alone()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));
		await client.CallToolAsync("TaskCreate", "{\"text\":\"a\"}");

		string? result = null;
		try
		{
			result = await client.CallToolAsync("TaskUpdate", "{\"id\":99,\"status\":\"completed\"}");
		}
		catch (Exception ex)
		{
			result = ex.Message;
		}

		Assert.Contains("99", result);
		Assert.Equal([PlanStatus.Pending], client.Plan.Select(s => s.Status));
	}

	[Fact]
	public async Task An_unknown_subagent_type_is_an_error_and_starts_no_helper()
	{
		var chat = new RoutedChat(c => !AnyResult(c.Messages) ? CallTool("Agent", new { prompt = "look", subagent_type = "no-such-type" }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		Assert.Empty(chat.Helpers);
		Assert.Empty(client.Helpers);
		Assert.Contains("subagent_type", chat.Main[1].LastToolResult);
		Assert.StartsWith("Error", chat.Main[1].LastToolResult);
	}

	[Fact]
	public async Task An_unreadable_agent_file_is_skipped_and_the_good_ones_still_load()
	{
		if (OperatingSystem.IsWindows() || Environment.UserName == "root")
			return;
		var good = "good-" + Guid.NewGuid().ToString("N")[..8];
		var folder = Path.Combine(Workspace, ".beancode", "agents");
		Directory.CreateDirectory(folder);
		var locked = Path.Combine(folder, "locked.md");
		File.WriteAllText(locked, AgentFile("locked", "Cannot be read."));
		File.WriteAllText(Path.Combine(folder, good + ".md"), AgentFile(good, "Works."));
		File.SetUnixFileMode(locked, UnixFileMode.None);
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));

		var loaded = client.Agents.Load();

		Assert.Contains(good, loaded.Keys);
		Assert.DoesNotContain("locked", loaded.Keys);
	}

	[Fact]
	public async Task Session_agents_override_a_file_of_the_same_name()
	{
		var name = "same-" + Guid.NewGuid().ToString("N")[..8];
		Directory.CreateDirectory(Path.Combine(Workspace, ".beancode", "agents"));
		File.WriteAllText(Path.Combine(Workspace, ".beancode", "agents", name + ".md"), AgentFile(name, "From the file."));
		var chat = new RoutedChat(c => c.IsHelper ? Say("Ran.") : !AnyResult(c.Messages)
			? CallTool("Agent", new { prompt = "go", subagent_type = name }) : Say("Done."));
		await using var client = NewClient(chat, new Dictionary<string, AgentDefinition> { [name] = new("From the flag.", "You come from the flag.", ["Glob"]) });

		await AskAsync(client, "go");

		Assert.Equal(["Glob"], chat.Helpers[0].Tools);
		Assert.Contains("from the flag", chat.Helpers[0].Options!.Instructions);
	}

	[Fact]
	public async Task A_notification_is_delivered_exactly_once_even_when_more_rounds_follow()
	{
		var finished = new ManualResetEventSlim();
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
				return Say("Unique-result-77.");
			return c.MainIndex switch
			{
				0 => CallTool("Agent", new { prompt = "compute", run_in_background = true }),
				1 => WaitThenCall(finished),
				2 => CallTool("get_datetime", new { }, "c3"),
				_ => Say("Done."),
			};
		});
		await using var client = NewClient(chat);
		client.Jobs.Finished += _ => finished.Set();

		await AskAsync(client, "go");
		var next = await AskAsync(client, "and again");

		Assert.NotEmpty(next);
		foreach (var call in chat.Main.Skip(2))
			Assert.Equal(1, call.AllText.Split("<agent-notification").Length - 1);
		Assert.Equal(1, chat.Main[^1].AllText.Split("Unique-result-77.").Length - 1);
		Assert.False(client.HasNotifications);
	}

	[Fact]
	public async Task Two_background_helpers_each_produce_their_own_notification()
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Report of " + (c.AllText.Contains("alpha") ? "alpha" : "beta")) : c.MainIndex switch
		{
			0 => CallTool("Agent", new { prompt = "alpha", run_in_background = true }),
			1 => CallTool("Agent", new { prompt = "beta", run_in_background = true }, "c2"),
			_ => Say("Started both."),
		});
		await using var client = NewClient(chat);

		await AskAsync(client, "go");
		await WaitUntil(() => client.Helpers.Count == 2 && client.Helpers.All(h => h.State == HelperState.Done));
		await WaitUntil(() => client.Jobs.List().Count(j => j.AgentId is not null && j.Status != BackgroundStatus.Running) == 2);
		await Task.Delay(100);
		await AskAsync(client, "what happened");

		var last = chat.Main[^1].AllText;
		Assert.Equal(1, last.Split("<agent-notification agent_id=\"agent-1\"").Length - 1);
		Assert.Equal(1, last.Split("<agent-notification agent_id=\"agent-2\"").Length - 1);
		Assert.False(client.HasNotifications);
	}

	[Fact]
	public async Task SendMessage_twice_keeps_growing_the_same_history()
	{
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
				return Say("Answer " + c.Messages.Count(m => m.Role == ChatRole.User));
			return c.MainIndex switch
			{
				0 => CallTool("Agent", new { prompt = "q1" }),
				1 => CallTool("SendMessage", new { to = "agent-1", message = "q2" }, "c2"),
				2 => CallTool("SendMessage", new { to = "agent-1", message = "q3" }, "c3"),
				_ => Say("Done."),
			};
		});
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		var third = chat.Helpers[2];
		Assert.Contains("q1", third.AllText);
		Assert.Contains("q2", third.AllText);
		Assert.Contains("q3", third.AllText);
		Assert.Single(client.Helpers);
	}

	[Fact]
	public async Task The_start_hook_fires_for_each_helper_of_a_call_and_the_stop_hook_carries_its_own_summary()
	{
		var starts = new List<string>();
		var stops = new List<(string Id, string Summary)>();
		var hooks = new AgentHooks
		{
			SubagentStart = [new HookMatcher<SubagentStartInput>((input, _, _) => { lock (starts) starts.Add(input.AgentId); return Task.FromResult(HookOutput.Proceed); })],
			SubagentStop = [new HookMatcher<SubagentStopInput>((input, _, _) => { lock (stops) stops.Add((input.AgentId, input.Summary)); return Task.FromResult(HookOutput.Proceed); })],
		};
		var chat = new RoutedChat(c => c.IsHelper ? Say("S:" + (c.AllText.Contains("one") ? "one" : "two")) : !AnyResult(c.Messages)
			? CallTool("Agent", new { prompts = new[] { "one", "two" } }) : Say("Done."));
		await using var client = NewClient(chat, hooks: hooks);

		await AskAsync(client, "go");

		Assert.Equal(["agent-1", "agent-2"], starts.Order());
		Assert.Equal(2, stops.Count);
		Assert.Equal(["S:one", "S:two"], stops.Select(s => s.Summary).Order());
	}

	[Fact]
	public async Task A_late_finish_after_a_stop_adds_no_second_note_and_keeps_the_helper_stopped()
	{
		var started = new ManualResetEventSlim();
		var release = new ManualResetEventSlim();
		var returned = new ManualResetEventSlim();
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
			{
				started.Set();
				release.Wait(TimeSpan.FromSeconds(10));
				returned.Set();
				return Say("Late result.");
			}
			return c.MainIndex == 0 ? CallTool("Agent", new { prompt = "slow", run_in_background = true }) : Say("Started.");
		});
		await using var client = NewClient(chat);
		var raised = 0;
		client.NotificationsReady += () => Interlocked.Increment(ref raised);

		await AskAsync(client, "go");
		Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
		Assert.True(client.Jobs.Stop("b1"));
		Assert.True(client.HasNotifications);
		Assert.Equal(HelperState.Stopped, client.Helpers[0].State);

		release.Set();
		Assert.True(returned.Wait(TimeSpan.FromSeconds(10)));
		await Task.Delay(300);

		var notes = client.TakeNotifications()!;
		Assert.Equal(1, notes.Split("<agent-notification").Length - 1);
		Assert.Contains("status=\"stopped\"", notes);
		Assert.DoesNotContain("Late result.", notes);
		Assert.Null(client.TakeNotifications());
		Assert.Equal(HelperState.Stopped, client.Helpers[0].State);
		Assert.DoesNotContain("Late result.", client.Helpers[0].Summary ?? "");
		Assert.Equal(0, raised);
	}
}
