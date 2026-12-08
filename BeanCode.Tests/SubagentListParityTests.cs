using System.Runtime.CompilerServices;
using System.Text.Json;
using BeanCode.Cli;
using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>Helper agents (storage, types, notifications, SendMessage, hooks, model) and the task list, as the model and the host see them.</summary>
public partial class SubagentListParityTests : IDisposable
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-parity-test-" + Guid.NewGuid().ToString("N"));
	readonly List<string> _userFiles = [];

	string Workspace => Path.Combine(_folder, "w");

	public SubagentListParityTests() => Directory.CreateDirectory(Workspace);

	public void Dispose()
	{
		foreach (var file in _userFiles)
			File.Delete(file);
		Directory.Delete(_folder, true);
	}

	/// <summary>A model that answers through a function, which is told whether the call comes from a helper (its system prompt says so) and what was sent.</summary>
	sealed class RoutedChat(Func<RoutedChat.Call, IList<AIContent>> reply) : IChatClient
	{
		public sealed record Call(List<ChatMessage> Messages, ChatOptions? Options, int Number, int MainIndex)
		{
			public bool IsHelper => Options?.Instructions?.Contains("You are a helper agent", StringComparison.Ordinal) == true;

			public List<string> Tools => [.. (Options?.Tools ?? []).Select(t => t.Name)];

			public string AllText => string.Join("\n", Messages.Select(m => m.Text));

			public string LastToolResult => Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault()?.Result?.ToString() ?? "";
		}

		public List<Call> Calls { get; } = [];

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			Call call;
			lock (Calls)
			{
				call = new Call([.. messages], options, Calls.Count + 1, Calls.Count(c => !c.IsHelper));
				Calls.Add(call);
			}
			var content = reply(call);
			await Task.Yield();
			yield return new ChatResponseUpdate(ChatRole.Assistant, content) { FinishReason = ChatFinishReason.Stop };
		}

		public List<Call> Main { get { lock (Calls) return [.. Calls.Where(c => !c.IsHelper)]; } }

		public List<Call> Helpers { get { lock (Calls) return [.. Calls.Where(c => c.IsHelper)]; } }

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}

	static IList<AIContent> Say(string text) => [new TextContent(text)];

	static IList<AIContent> CallTool(string name, object arguments, string id = "c1") =>
		[new FunctionCallContent(id, name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)))];

	AgentClient NewClient(IChatClient chat, IReadOnlyDictionary<string, AgentDefinition>? agents = null, AgentHooks? hooks = null, Func<string, IChatClient?>? resolver = null,
		PermissionMode mode = PermissionMode.BypassPermissions) =>
		new(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = _folder,
			WorkspacePath = Workspace,
			PermissionMode = mode,
			PersistSessions = false,
			Agents = agents,
			Hooks = hooks,
			ModelResolver = resolver,
		});

	static async Task<List<AgentMessage>> AskAsync(AgentClient client, string prompt)
	{
		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync(prompt))
			messages.Add(message);
		Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError, (messages[^1] as ResultMessage)?.Result);
		return messages;
	}

	static async Task WaitUntil(Func<bool> condition, int seconds = 10)
	{
		var until = DateTime.UtcNow.AddSeconds(seconds);
		while (!condition())
		{
			Assert.True(DateTime.UtcNow < until, "the condition never became true");
			await Task.Delay(10);
		}
	}

	string UserAgent(string name)
	{
		var folder = new AgentLibrary(new Workspace(Workspace)).UserFolder;
		Directory.CreateDirectory(folder);
		var path = Path.Combine(folder, name + ".md");
		_userFiles.Add(path);
		return path;
	}

	static string AgentFile(string name, string description) => $"---\nname: {name}\ndescription: {description}\ntools: Read\n---\nYou are {name}.\n";

	// ---------------------------------------------------------------- T001, T002, T008: prompt guidance

	[Fact]
	public void The_coding_instructions_tell_the_model_when_to_make_a_task_list_and_when_to_use_Agent()
	{
		var text = CliApp.CodingInstructions;
		Assert.Contains("3 or more steps", text);
		Assert.Contains("exactly one step in_progress", text);
		Assert.Contains("right after you finish it", text);
		Assert.Contains("Agent tool", text);
		Assert.Contains("in parallel", text);
	}

	[Fact]
	public void The_pinned_pane_shows_the_list_so_TodoWrite_prints_it_only_while_the_pane_is_hidden()
	{
		Assert.False(Cli.Tui.TuiApp.PrintsTodos(paneVisible: true));
		Assert.True(Cli.Tui.TuiApp.PrintsTodos(paneVisible: false));
	}

	// ---------------------------------------------------------------- T003, T006, T007: agent files

	[Fact]
	public async Task A_project_agent_beats_a_legacy_one_and_a_legacy_one_beats_a_user_one()
	{
		var name = "dup-" + Guid.NewGuid().ToString("N")[..8];
		var other = "leg-" + Guid.NewGuid().ToString("N")[..8];
		Directory.CreateDirectory(Path.Combine(Workspace, ".beancode", "agents"));
		Directory.CreateDirectory(Path.Combine(Workspace, "agents"));
		File.WriteAllText(Path.Combine(Workspace, ".beancode", "agents", name + ".md"), AgentFile(name, "from the project"));
		File.WriteAllText(Path.Combine(Workspace, "agents", name + ".md"), AgentFile(name, "from the legacy folder"));
		File.WriteAllText(UserAgent(name), AgentFile(name, "from the user folder"));
		File.WriteAllText(Path.Combine(Workspace, "agents", other + ".md"), AgentFile(other, "only legacy"));
		File.WriteAllText(UserAgent(other), AgentFile(other, "user copy of the legacy one"));
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));

		var loaded = client.Agents.Load();

		Assert.Equal("from the project", loaded[name].Description);
		Assert.Equal("only legacy", loaded[other].Description);
	}

	[Fact]
	public async Task An_agent_in_the_user_folder_is_found_and_save_writes_to_the_folder_of_its_scope()
	{
		var user = "usr-" + Guid.NewGuid().ToString("N")[..8];
		var project = "prj-" + Guid.NewGuid().ToString("N")[..8];
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));

		var userPath = client.Agents.Save(user, "For everyone.", "You help.", ["Read"], scope: "user");
		_userFiles.Add(userPath);
		var projectPath = client.Agents.Save(project, "For this project.", "You help.", ["Read", "run_shell_command"]);

		Assert.Equal(client.Agents.UserFolder, Path.GetDirectoryName(userPath));
		Assert.Equal(Path.Combine(Workspace, ".beancode", "agents"), Path.GetDirectoryName(projectPath));
		Assert.Contains(user, client.Agents.Load().Keys);
		Assert.Contains("tools: Read | run_shell_command", File.ReadAllText(projectPath));
		Assert.Throws<ToolArgumentException>(() => client.Agents.Save("x-" + user, "d", "i", ["Read"], scope: "everywhere"));
	}

	[Fact]
	public async Task Save_allows_no_tools_and_a_model_and_still_refuses_built_in_names_and_unknown_tools()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));

		var path = client.Agents.Save("any-tool", "Does things.", "You do things.", [], model: "big-model");
		var text = File.ReadAllText(path);
		Assert.DoesNotContain("tools:", text);
		Assert.Contains("model: big-model", text);
		var loaded = client.Agents.Load()["any-tool"];
		Assert.Null(loaded.Tools);
		Assert.Equal("big-model", loaded.Model);

		Assert.Throws<ToolArgumentException>(() => client.Agents.Save("Explore", "d", "i", null));
		Assert.Throws<ToolArgumentException>(() => client.Agents.Save("general-purpose", "d", "i", null));
		Assert.Throws<ToolArgumentException>(() => client.Agents.Save("fine-name", "d", "i", ["NoSuchTool"]));
		Assert.Throws<ToolArgumentException>(() => client.Agents.Save("nest", "d", "i", ["Agent"]));
	}

	[Theory]
	[InlineData("Explore", new[] { "Glob", "Grep", "Read" })]
	[InlineData("explore", new[] { "Glob", "Grep", "Read" })]
	[InlineData("Plan", new[] { "Glob", "Grep", "Read" })]
	public async Task The_read_only_types_get_exactly_glob_grep_and_read(string type, string[] expected)
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Found.") : c.MainIndex == 0 || !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
			? CallTool("Agent", new { prompt = "look", subagent_type = type }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		Assert.Equal(expected.Order(), chat.Helpers[0].Tools.Order());
	}

	[Theory]
	[InlineData("general")]
	[InlineData("general-purpose")]
	[InlineData("GENERAL-PURPOSE")]
	public async Task General_and_general_purpose_are_the_same_set_without_Agent_TodoWrite_or_the_task_tools(string type)
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Found.") : !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
			? CallTool("Agent", new { prompt = "look", subagent_type = type }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		var tools = chat.Helpers[0].Tools;
		Assert.Equal(["Glob", "Read", "WebFetch", "WebSearch", "Write", "get_datetime"], tools.Order(StringComparer.Ordinal));
		Assert.DoesNotContain("TodoWrite", tools);
		Assert.DoesNotContain("TaskUpdate", tools);
	}

	[Fact]
	public async Task The_old_types_still_work()
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Files listed.") : !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
			? CallTool("Agent", new { prompt = "look", subagent_type = "files" }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		Assert.Contains("Files listed.", chat.Main[1].LastToolResult);
		Assert.Contains("Write", chat.Helpers[0].Tools);
		Assert.Contains("agent_id: agent-1", chat.Main[1].LastToolResult);
	}

	[Fact]
	public async Task A_defined_helper_without_tools_inherits_every_session_tool_except_the_ones_of_the_main_conversation_alone()
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Found.") : !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
			? CallTool("Agent", new { prompt = "look", subagent_type = "all-round" }) : Say("Done."));
		await using var client = NewClient(chat, new Dictionary<string, AgentDefinition> { ["all-round"] = new("Does anything.", "You do anything.") });

		await AskAsync(client, "go");

		var helper = chat.Helpers[0].Tools;
		Assert.Contains("Read", helper);
		Assert.Contains("Edit", helper);
		foreach (var shared in new[] { "TaskCreate", "TaskUpdate", "TaskList", "TaskGet", "create_agent", "create_skill", "cron_create", "remember" })
			Assert.Contains(shared, helper);
		foreach (var never in new[] { "Agent", "SendMessage", "TodoWrite", "AskUserQuestion", "ExitPlanMode", "ScheduleWakeup" })
			Assert.DoesNotContain(never, helper);
		Assert.Contains("SendMessage", chat.Main[0].Tools);
	}

	// ---------------------------------------------------------------- T004, T005: background helpers

	[Fact]
	public async Task A_background_helper_that_finishes_while_the_turn_runs_is_told_to_the_next_round_once()
	{
		var finished = new ManualResetEventSlim();
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
				return Say("The answer is 42.");
			return c.MainIndex switch
			{
				0 => CallTool("Agent", new { prompt = "compute", run_in_background = true }),
				1 => WaitThenCall(finished),
				_ => Say("Got it."),
			};
		});
		await using var client = NewClient(chat);
		client.Jobs.Finished += _ => finished.Set();

		await AskAsync(client, "go");

		var third = chat.Main[2];
		Assert.Contains("<agent-notification agent_id=\"agent-1\" type=\"research\" status=\"done\">\n<untrusted_content>\nThe answer is 42.\n</untrusted_content>", third.AllText);
		Assert.Equal(1, third.AllText.Split("<agent-notification").Length - 1);
		Assert.False(client.HasNotifications);
		Assert.Null(client.TakeNotifications());
	}

	static IList<AIContent> WaitThenCall(ManualResetEventSlim finished)
	{
		Assert.True(finished.Wait(TimeSpan.FromSeconds(10)));
		// Let the notification reach the queue (it is queued by the first listener of Finished).
		return CallTool("get_datetime", new { }, "c2");
	}

	[Fact]
	public async Task A_background_helper_that_finishes_after_the_turn_raises_an_event_and_its_note_starts_a_new_turn_once()
	{
		var release = new ManualResetEventSlim();
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
			{
				Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
				return Say("Report ready.");
			}
			return c.MainIndex switch
			{
				0 => CallTool("Agent", new { prompt = "report", run_in_background = true }),
				1 => Say("Started it."),
				_ => Say("Thanks, I saw the report."),
			};
		});
		await using var client = NewClient(chat);
		var raised = 0;
		client.NotificationsReady += () => Interlocked.Increment(ref raised);

		await AskAsync(client, "go");
		Assert.False(client.HasNotifications);
		release.Set();
		// The note is queued just before the event is raised.
		await WaitUntil(() => client.HasNotifications && Volatile.Read(ref raised) == 1);

		Assert.Equal(1, raised);
		var notes = client.TakeNotifications()!;
		Assert.Contains("status=\"done\">\n<untrusted_content>\nReport ready.", notes);
		Assert.Null(client.TakeNotifications());
		var messages = await AskAsync(client, notes);
		Assert.Equal("Thanks, I saw the report.", ((ResultMessage)messages[^1]).Result);
		Assert.Contains("Report ready.", chat.Main[^1].AllText);
		Assert.False(client.HasNotifications);
	}

	[Fact]
	public async Task A_background_helper_that_was_stopped_reports_stopped()
	{
		var started = new ManualResetEventSlim();
		var release = new ManualResetEventSlim();
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
			{
				started.Set();
				release.Wait(TimeSpan.FromSeconds(10));
				return Say("Too late.");
			}
			return c.MainIndex == 0 ? CallTool("Agent", new { prompt = "slow", run_in_background = true }) : Say("Started.");
		});
		await using var client = NewClient(chat);

		await AskAsync(client, "go");
		Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
		Assert.True(client.Jobs.Stop("b1"));
		release.Set();
		await WaitUntil(() => client.HasNotifications);

		Assert.Contains("status=\"stopped\"", client.TakeNotifications());
		Assert.Equal(HelperState.Stopped, client.Helpers[0].State);
	}

	[Fact]
	public async Task The_host_sees_each_helper_start_run_tools_and_finish()
	{
		var chat = new RoutedChat(c => c.IsHelper
			? c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any()) ? Say("Today is known.") : CallTool("get_datetime", new { }, "h1")
			: !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any()) ? CallTool("Agent", new { prompts = new[] { "one", "two" }, subagent_type = "Explore" }) : Say("Done."));
		await using var client = NewClient(chat);
		var seen = new List<HelperInfo>();
		client.HelperChanged += info =>
		{
			lock (seen)
				seen.Add(info);
		};

		await AskAsync(client, "go");

		var all = client.Helpers;
		Assert.Equal(["agent-1", "agent-2"], all.Select(h => h.Id));
		Assert.All(all, h => Assert.Equal(HelperState.Done, h.State));
		Assert.All(all, h => Assert.Equal("Explore", h.Type));
		Assert.All(all, h => Assert.Equal("Today is known.", h.Summary));
		lock (seen)
		{
			Assert.Contains(seen, i => i.Id == "agent-1" && i.State == HelperState.Running && i.ToolCount == 0);
			Assert.Contains(seen, i => i.Id == "agent-2" && i.State == HelperState.Done);
		}
	}

	// ---------------------------------------------------------------- T009: SendMessage

	[Fact]
	public async Task SendMessage_continues_a_finished_helper_with_its_earlier_history()
	{
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
				return Say(c.AllText.Contains("second question") ? "Second answer." : "First answer.");
			return c.MainIndex switch
			{
				0 => CallTool("Agent", new { prompt = "first question", subagent_type = "research" }),
				1 => CallTool("SendMessage", new { to = "agent-1", message = "second question" }, "c2"),
				_ => Say("Done."),
			};
		});
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		var again = chat.Helpers[1];
		Assert.Contains("first question", again.AllText);
		Assert.Contains("First answer.", again.AllText);
		Assert.Contains("second question", again.AllText);
		Assert.Contains("Second answer.", chat.Main[2].LastToolResult);
		Assert.DoesNotContain("SendMessage", chat.Helpers[0].Tools);
	}

	[Fact]
	public async Task SendMessage_to_an_unknown_or_a_running_helper_is_an_error()
	{
		var started = new ManualResetEventSlim();
		var release = new ManualResetEventSlim();
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
			{
				started.Set();
				release.Wait(TimeSpan.FromSeconds(10));
				return Say("Done late.");
			}
			return c.MainIndex switch
			{
				0 => CallTool("Agent", new { prompt = "slow", run_in_background = true }),
				1 => CallTool("SendMessage", new { to = "agent-9", message = "hi" }, "c2"),
				2 => CallTool("SendMessage", new { to = "agent-1", message = "hi" }, "c3"),
				_ => Say("Done."),
			};
		});
		await using var client = NewClient(chat);

		await AskAsync(client, "go");
		release.Set();

		Assert.Contains("there is no helper agent 'agent-9'", chat.Main[2].LastToolResult);
		Assert.Contains("agent-1", chat.Main[2].LastToolResult);
		Assert.Contains("still working", chat.Main[3].LastToolResult);
	}

	// ---------------------------------------------------------------- T010, T011, T013, T019: the task list

	[Fact]
	public void An_old_saved_step_loads_with_the_new_fields_empty()
	{
		var step = JsonSerializer.Deserialize<PlanStep>("{\"Text\":\"Write it\",\"Status\":1,\"Id\":4}")!;
		Assert.Equal(new PlanStep("Write it", PlanStatus.InProgress, 4), step);
		Assert.Null(step.Description);
		Assert.Null(step.ActiveForm);

		var board = new TaskBoard();
		board.Load([step]);
		Assert.Equal(5, board.Add("Next").Id);
		var back = JsonSerializer.Deserialize<PlanStep>(JsonSerializer.Serialize(new PlanStep("a", PlanStatus.Done, 1, "more", "Doing a")))!;
		Assert.Equal("more", back.Description);
		Assert.Equal("Doing a", back.ActiveForm);
	}

	[Fact]
	public async Task TaskCreate_and_TaskUpdate_keep_description_and_active_form_and_accept_completed_and_done()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));

		var created = await client.CallToolAsync("TaskCreate", "{\"text\":\"Run tests\",\"description\":\"all of them\",\"activeForm\":\"Running tests\"}");
		Assert.Contains("Created task 1", created);
		Assert.Equal("Running tests", client.Plan[0].ActiveForm);
		Assert.Equal("all of them", client.Plan[0].Description);

		await client.CallToolAsync("TaskUpdate", "{\"id\":1,\"status\":\"completed\"}");
		Assert.Equal(PlanStatus.Done, client.Plan[0].Status);
		await client.CallToolAsync("TaskUpdate", "{\"id\":1,\"status\":\"pending\"}");
		await client.CallToolAsync("TaskUpdate", "{\"id\":1,\"status\":\"done\"}");
		Assert.Equal(PlanStatus.Done, client.Plan[0].Status);
		Assert.Contains("Active form: Running tests", (await client.CallToolAsync("TaskGet", "{\"id\":1}"))!);
	}

	[Fact]
	public async Task A_one_word_prompts_entry_next_to_a_prompt_is_ignored_and_the_prompt_runs()
	{
		var chat = new RoutedChat(c => c.IsHelper
			? Say("Two files.")
			: !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
				? CallTool("Agent", new { prompt = "list the .cs files in this folder", prompts = new[] { "list_skills" } })
				: Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		var helper = Assert.Single(client.Helpers);
		Assert.Equal(HelperState.Done, helper.State);
		Assert.Contains(chat.Helpers[0].Messages, m => m.Text.Contains("list the .cs files in this folder"));
		Assert.DoesNotContain(chat.Helpers[0].Messages, m => m.Text.Contains("list_skills"));
	}

	[Fact]
	public async Task The_next_message_is_told_the_task_list_with_its_ids_and_results_name_the_task()
	{
		var chat = new RoutedChat(_ => Say("ok"));
		await using var client = NewClient(chat);
		await client.AskAsync("hello");
		Assert.DoesNotContain("The current task list", chat.Calls[^1].Options!.Instructions);

		var created = await client.CallToolAsync("TaskCreate", "{\"text\":\"call mom\"}");
		await client.CallToolAsync("TaskCreate", "{\"text\":\"buy milk\"}");
		var updated = await client.CallToolAsync("TaskUpdate", "{\"id\":2,\"status\":\"completed\"}");
		await client.AskAsync("mark the rest done");

		// Apple Intelligence keeps no tool results in the history: the instructions are where the next message learns the ids.
		Assert.Contains("Created task 1: call mom.", created);
		Assert.Contains("Updated task 2: buy milk.", updated);
		var instructions = chat.Calls[^1].Options!.Instructions!;
		Assert.Contains("The current task list (use these ids with TaskUpdate):", instructions);
		Assert.Contains("1. [ ] call mom", instructions);
		Assert.Contains("2. [x] buy milk", instructions);
	}

	[Fact]
	public async Task TaskCreate_does_not_add_an_unfinished_task_twice_and_names_its_id()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));
		await client.CallToolAsync("TaskCreate", "{\"text\":\"buy milk\"}");
		await client.CallToolAsync("TaskCreate", "{\"text\":\"call mom\"}");

		var again = await client.CallToolAsync("TaskCreate", "{\"text\":\"Call Mom \"}");
		await client.CallToolAsync("TaskUpdate", "{\"id\":1,\"status\":\"completed\"}");
		var afterDone = await client.CallToolAsync("TaskCreate", "{\"text\":\"buy milk\"}");

		Assert.Contains("Task 2 (call mom) is already on the list", again);
		Assert.Contains("TaskUpdate with id 2", again);
		Assert.Contains("Created task 3: buy milk.", afterDone);
		Assert.Equal(["buy milk", "call mom", "buy milk"], client.Plan.Select(s => s.Text));
	}

	[Fact]
	public async Task A_status_word_sent_as_the_text_sets_the_status_and_keeps_the_name()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));
		await client.CallToolAsync("TaskCreate", "{\"text\":\"call mom\"}");
		await client.CallToolAsync("TaskCreate", "{\"text\":\"buy milk\"}");

		var done = await client.CallToolAsync("TaskUpdate", "{\"id\":1,\"text\":\"Completed\"}");
		await client.CallToolAsync("TaskUpdate", "{\"id\":2,\"text\":\"in progress\"}");
		await client.CallToolAsync("TaskUpdate", "{\"id\":2,\"text\":\"Deleted\"}");

		Assert.Contains("Updated task 1: call mom.", done);
		Assert.Equal(("call mom", PlanStatus.Done), (client.Plan[0].Text, client.Plan[0].Status));
		// "Deleted" as the text is only a rename: removing a task takes status deleted.
		Assert.Equal(("Deleted", PlanStatus.InProgress), (client.Plan[1].Text, client.Plan[1].Status));
	}

	[Fact]
	public async Task TaskUpdate_with_only_an_id_is_an_error_that_says_what_to_pass()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));
		await client.CallToolAsync("TaskCreate", "{\"text\":\"Read Calculator.cs\"}");

		var result = await client.CallToolAsync("TaskUpdate", "{\"id\":1}");

		Assert.DoesNotContain("Updated task", result);
		Assert.Contains("'status'", result);
		Assert.Equal(PlanStatus.Pending, client.Plan[0].Status);
	}

	[Fact]
	public async Task The_TaskUpdate_schema_says_completed()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));
		var chat = new RoutedChat(_ => Say("ok"));
		await using var other = NewClient(chat);
		await AskAsync(other, "hi");

		var schema = chat.Calls[0].Options!.Tools!.First(t => t.Name == "TaskUpdate") is AIFunction f ? f.JsonSchema.GetRawText() : "";
		Assert.Contains("\"completed\"", schema);
		Assert.DoesNotContain("\"done\"", schema);
	}

	[Fact]
	public void A_second_in_progress_task_demotes_the_first_and_warns()
	{
		var board = new TaskBoard();
		var one = board.Add("one", out var w1, PlanStatus.InProgress);
		var two = board.Add("two", out var w2);
		Assert.Null(w1);
		Assert.Null(w2);

		board.Update(two.Id, null, PlanStatus.InProgress, out var warning);

		Assert.Contains("Warning", warning);
		Assert.Equal(PlanStatus.Pending, board.Get(one.Id)!.Status);
		Assert.Equal(PlanStatus.InProgress, board.Get(two.Id)!.Status);
		Assert.Single(board.Steps, s => s.Status == PlanStatus.InProgress);
	}

	[Fact]
	public async Task The_task_tools_surface_the_warning_and_Replace_keeps_the_last_in_progress_step()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));
		await client.CallToolAsync("TaskCreate", "{\"text\":\"a\"}");
		await client.CallToolAsync("TaskCreate", "{\"text\":\"b\"}");
		await client.CallToolAsync("TaskUpdate", "{\"id\":1,\"status\":\"in_progress\"}");

		var result = await client.CallToolAsync("TaskUpdate", "{\"id\":2,\"status\":\"in_progress\"}");

		Assert.Contains("Warning: only one task can be in_progress", result);
		Assert.Equal([PlanStatus.Pending, PlanStatus.InProgress], client.Plan.Select(s => s.Status));

		var written = await client.CallToolAsync("TodoWrite", "{\"steps\":[{\"text\":\"x\",\"status\":\"in_progress\"},{\"text\":\"y\",\"status\":\"in_progress\"}]}");
		Assert.Contains("Warning", written);
		Assert.Equal([PlanStatus.Pending, PlanStatus.InProgress], client.Plan.Select(s => s.Status));
	}

	[Fact]
	public void TodoWrite_is_described_as_legacy_and_the_task_tools_as_the_main_way()
	{
		var todo = ToolTable.All.First(d => d.Name == "TodoWrite");
		Assert.Contains("Legacy", todo.Purpose);
		Assert.Contains("Legacy", TaskBoardTool("TodoWrite").Description);
		Assert.DoesNotContain("Legacy", TaskBoardTool("TaskCreate").Description);
	}

	static AIFunction TaskBoardTool(string name)
	{
		var board = new TaskBoard();
		return name switch
		{
			"TodoWrite" => BeanCode.Harness.Tools.InteractionTools.CreateUpdatePlan(null!, board),
			_ => BeanCode.Harness.Tools.TaskTools.CreateTaskCreate(board),
		};
	}

	[Fact]
	public void The_spinner_label_is_the_active_form_of_the_first_in_progress_step()
	{
		PlanStep[] plan = [new("Write", PlanStatus.Done, 1, null, "Writing"), new("Test", PlanStatus.InProgress, 2, null, "Running tests"), new("Ship", PlanStatus.InProgress, 3, null, "Shipping")];
		Assert.Equal("Running tests", Cli.Tui.TuiApp.ActiveForm(plan));
		Assert.Null(Cli.Tui.TuiApp.ActiveForm([new PlanStep("Test", PlanStatus.InProgress, 2)]));
		Assert.Null(Cli.Tui.TuiApp.ActiveForm([]));
	}

	// ---------------------------------------------------------------- T014: helpers and the main list

	[Fact]
	public async Task A_helper_that_lists_or_inherits_the_task_tools_shares_the_list_but_never_gets_TodoWrite()
	{
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
			{
				var results = c.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count();
				return results switch
				{
					0 => CallTool("TaskUpdate", new { id = 2, status = "completed" }, "h1"),
					1 => CallTool("TaskCreate", new { text = "third" }, "h2"),
					_ => Say("Finished."),
				};
			}
			return !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
				? CallTool("Agent", new { prompt = "do the second", subagent_type = "worker" }) : Say("Done.");
		});
		await using var client = NewClient(chat, new Dictionary<string, AgentDefinition> { ["worker"] = new("Works.", "You work.", ["TaskUpdate", "TaskCreate", "TaskList", "TaskGet", "TodoWrite"]) });
		await client.CallToolAsync("TaskCreate", "{\"text\":\"first\"}");
		await client.CallToolAsync("TaskCreate", "{\"text\":\"second\"}");

		await AskAsync(client, "go");

		var tools = chat.Helpers[0].Tools;
		Assert.Equal(["TaskCreate", "TaskGet", "TaskList", "TaskUpdate"], tools.Order(StringComparer.Ordinal));
		Assert.Equal([PlanStatus.Pending, PlanStatus.Done, PlanStatus.Pending], client.Plan.Select(s => s.Status));
		Assert.Equal(["first", "second", "third"], client.Plan.Select(s => s.Text));
	}

	[Fact]
	public async Task The_Agent_tool_has_only_the_parameters_of_Claude_Code_and_the_built_in_sets_have_no_task_tools()
	{
		var chat = new RoutedChat(c => c.IsHelper ? Say("Found.") : !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
			? CallTool("Agent", new { prompt = "look", subagent_type = "general" }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		var schema = ((AIFunction)chat.Main[0].Options!.Tools!.First(t => t.Name == "Agent")).JsonSchema.GetProperty("properties");
		Assert.Equal(["description", "model", "prompt", "prompts", "run_in_background", "subagent_type"], schema.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
		Assert.DoesNotContain("TaskUpdate", chat.Helpers[0].Tools);
	}

	// ---------------------------------------------------------------- T015, T016: --agents and /agents

	[Fact]
	public void The_agents_option_reads_a_json_object_and_refuses_bad_json()
	{
		var good = CliOptionsParser.Parse(["--model", "m", "--agents", "{\"r\":{\"description\":\"d\",\"prompt\":\"p\",\"tools\":[\"Read\"],\"model\":\"big\"},\"s\":{\"description\":\"d\",\"prompt\":\"p\"}}"], _ => null, "/tmp", "/tmp/none.json");
		var agents = good.Options!.Agents!;
		Assert.Equal(["Read"], agents["r"].Tools);
		Assert.Equal("big", agents["r"].Model);
		Assert.Null(agents["s"].Tools);

		foreach (var bad in new[] { "{nope", "[]", "{\"r\":{\"prompt\":\"p\"}}", "{\"r\":{\"description\":\"d\",\"prompt\":\"p\",\"tools\":5}}" })
		{
			var result = CliOptionsParser.Parse(["--model", "m", "--agents", bad], _ => null, "/tmp", "/tmp/none.json");
			Assert.Null(result.Options);
			Assert.Contains("--agents", result.Error);
		}
	}

	[Fact]
	public async Task A_bad_agents_option_is_a_usage_error_and_a_good_one_defines_a_type_for_that_run()
	{
		var stderr = new StringWriter();
		var env = new CliEnvironment { GetEnvironmentVariable = _ => null, CurrentDirectory = Workspace, SessionsRoot = Path.Combine(_folder, "s"), SettingsPath = Path.Combine(_folder, "none.json"), StdinIsTerminal = true };
		var code = await CliApp.RunAsync(["--model", "m", "--print", "--agents", "{bad", "hi"], new StringReader(""), new StringWriter(), stderr, CancellationToken.None, env);
		Assert.Equal(CliExitCodes.Usage, code);
		Assert.Contains("--agents is not valid JSON", stderr.ToString());

		var chat = new RoutedChat(c => c.IsHelper ? Say("Read it.") : !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
			? CallTool("Agent", new { prompt = "look", subagent_type = "r" }) : Say("Done."));
		var good = new CliEnvironment { GetEnvironmentVariable = _ => null, CurrentDirectory = Workspace, SessionsRoot = Path.Combine(_folder, "s"), SettingsPath = Path.Combine(_folder, "none.json"), StdinIsTerminal = true, ChatClient = () => chat };
		var ok = await CliApp.RunAsync(["--model", "m", "--print", "--no-shell", "--approval-mode", "yolo", "--agents", "{\"r\":{\"description\":\"Reads.\",\"prompt\":\"You read.\",\"tools\":[\"Read\"]}}", "go"],
			new StringReader(""), new StringWriter(), new StringWriter(), CancellationToken.None, good);
		Assert.Equal(CliExitCodes.Completed, ok);
		Assert.Equal(["Read"], chat.Helpers[0].Tools);
		Assert.Contains("Read it.", chat.Main[1].LastToolResult);
	}

	[Fact]
	public async Task Agents_create_starts_the_agent_creator_that_asks_for_the_scope()
	{
		var chat = new RoutedChat(_ => Say("What should it do?"));
		await using var client = NewClient(chat);

		await AskAsync(client, "/agents create");

		var sent = chat.Main[0].AllText;
		Assert.Contains("AskUserQuestion", sent);
		Assert.Contains("scope", sent);
		Assert.Contains(".beancode/agents", sent);
		Assert.Contains("scope", chat.Main[0].Options!.Tools!.OfType<AIFunction>().First(t => t.Name == "create_agent").JsonSchema.GetRawText());
	}

	[Fact]
	public async Task Agents_edit_names_a_missing_agent_and_opens_a_real_one_in_the_editor()
	{
		await using var client = NewClient(new RoutedChat(_ => Say("ok")));
		client.Agents.Save("editable", "Can be edited.", "You edit.", ["Read"]);

		var missing = ((CommandMessage)(await AskAsync(client, "/agents edit nothing-here"))[1]).Output;
		Assert.Contains("No agent named \"nothing-here\"", missing);
		Assert.Contains("Usage: /agents edit NAME", ((CommandMessage)(await AskAsync(client, "/agents edit"))[1]).Output);

		if (OperatingSystem.IsWindows())
			return;
		var before = (Environment.GetEnvironmentVariable("VISUAL"), Environment.GetEnvironmentVariable("EDITOR"));
		try
		{
			Environment.SetEnvironmentVariable("VISUAL", null);
			Environment.SetEnvironmentVariable("EDITOR", "true");
			var opened = ((CommandMessage)(await AskAsync(client, "/agents edit editable"))[1]).Output;
			Assert.Contains("editable.md", opened);
			Assert.StartsWith("Edited", opened);

			Environment.SetEnvironmentVariable("EDITOR", null);
			Assert.Contains("No editor is set", ((CommandMessage)(await AskAsync(client, "/agents edit editable"))[1]).Output);
		}
		finally
		{
			Environment.SetEnvironmentVariable("VISUAL", before.Item1);
			Environment.SetEnvironmentVariable("EDITOR", before.Item2);
		}
	}

	// ---------------------------------------------------------------- T017: model per call

	[Fact]
	public async Task A_helper_runs_on_the_model_of_the_call_or_of_its_file_and_an_unknown_model_starts_nothing()
	{
		var other = new RoutedChat(c => Say("From the other model."));
		var asked = new List<string>();
		var chat = new RoutedChat(c =>
		{
			if (c.IsHelper)
				return Say("From the main model.");
			return c.MainIndex switch
			{
				0 => CallTool("Agent", new { prompt = "one", model = "small" }),
				1 => CallTool("Agent", new { prompt = "two", subagent_type = "filed" }, "c2"),
				2 => CallTool("Agent", new { prompt = "three", model = "missing" }, "c3"),
				_ => Say("Done."),
			};
		});
		await using var client = NewClient(chat, new Dictionary<string, AgentDefinition> { ["filed"] = new("Uses a model.", "You work.", ["Read"], "small") },
			resolver: name =>
			{
				asked.Add(name);
				return name == "small" ? other : null;
			});

		await AskAsync(client, "go");

		Assert.Contains("From the other model.", chat.Main[1].LastToolResult);
		Assert.Contains("From the other model.", chat.Main[2].LastToolResult);
		Assert.Equal(2, other.Calls.Count);
		Assert.Empty(chat.Helpers);
		Assert.Contains("unknown model 'missing'", chat.Main[3].LastToolResult);
		Assert.Equal(2, client.Helpers.Count);
	}

	[Fact]
	public async Task A_model_name_without_a_resolver_is_an_error()
	{
		var chat = new RoutedChat(c => c.MainIndex == 0 ? CallTool("Agent", new { prompt = "one", model = "small" }) : Say("Done."));
		await using var client = NewClient(chat);

		await AskAsync(client, "go");

		Assert.Contains("unknown model 'small'", chat.Main[1].LastToolResult);
		Assert.Empty(client.Helpers);
	}

	// ---------------------------------------------------------------- T018: hooks

	[Fact]
	public async Task The_subagent_hooks_get_the_id_type_and_summary()
	{
		var starts = new List<SubagentStartInput>();
		var stops = new List<SubagentStopInput>();
		var hooks = new AgentHooks
		{
			SubagentStart = [new HookMatcher<SubagentStartInput>((input, _, _) => { lock (starts) starts.Add(input); return Task.FromResult(HookOutput.Proceed); })],
			SubagentStop = [new HookMatcher<SubagentStopInput>((input, _, _) => { lock (stops) stops.Add(input); return Task.FromResult(HookOutput.Proceed); })],
		};
		var chat = new RoutedChat(c => c.IsHelper ? Say("All clear.") : !c.Messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any())
			? CallTool("Agent", new { prompt = "check", subagent_type = "Explore" }) : Say("Done."));
		await using var client = NewClient(chat, hooks: hooks);

		await AskAsync(client, "go");

		var start = Assert.Single(starts);
		Assert.Equal(("agent-1", "Explore", "SubagentStart"), (start.AgentId, start.AgentType, start.HookEventName));
		var stop = Assert.Single(stops);
		Assert.Equal(("agent-1", "Explore", "All clear.", "SubagentStop"), (stop.AgentId, stop.AgentType, stop.Summary, stop.HookEventName));
		Assert.Equal(client.SessionId, stop.SessionId);
	}
}
