using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;
using Xunit.Abstractions;

namespace BeanCode.Tests;

/// <summary>
/// The on-device model has a 4,096-token window (note 22). Measured: the lazy start (instructions plus find_tools) is about 30% of it, but the definitions of all 31 built-in tools
/// together are about 4,100 tokens, so a model that answers find_tools with every name overflows the next call. find_tools therefore loads a few tools at a time and only while their definitions fit.
/// </summary>
public class AppleContextTests(ITestOutputHelper output) : IDisposable
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-apple-ctx-test-" + Guid.NewGuid().ToString("N"));

	public void Dispose()
	{
		if (Directory.Exists(_folder))
			Directory.Delete(_folder, true);
	}

	/// <summary>A client set up as the command line sets one up: lazy loading, the CLI's instructions, shell on or off, the small or the ordinary runtime.</summary>
	AgentClient Client(RoutedChat chat, bool shell = true, bool apple = true)
	{
		Directory.CreateDirectory(Path.Combine(_folder, "w"));
		var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = _folder,
			WorkspacePath = Path.Combine(_folder, "w"),
			PersistSessions = false,
			LazyToolLoading = true,
			ShellCommands = shell,
			ShellExecutor = shell ? new FakeShellExecutor() : null,
			Runtime = apple ? AgentOptions.ForAppleIntelligence() : AgentOptions.ForOpenAICompatible(routeToolsByRequest: false),
			AppendSystemPrompt = BeanCode.Cli.CliApp.CodingInstructions + "\n\nThe workspace folder is: " + Path.Combine(_folder, "w"),
		});
		return client;
	}

	static RoutedChat Idle() => new((_, _, _) => Task.FromResult(RoutedChat.Text("ok")));

	static List<string> AllNames(AgentClient client) => [.. AgentClient.BuiltInTools.Where(t => client.IsToolEnabled(t.Name)).Select(t => t.Name)];

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task The_lazy_start_with_or_without_the_shell_and_the_session_tools_takes_under_half_of_4096_tokens(bool shell)
	{
		await using var client = Client(Idle(), shell);
		await using var sessions = new SessionManager(client);

		var start = client.GetContextUsage();
		var names = AllNames(client);
		client._services.Loaded.Add(names);
		var everything = client.GetContextUsage();
		var shellTokens = ContextMeter.EstimateTools([BeanCode.Shell.ShellTool.Create(_folder)]);

		output.WriteLine($"shell={shell}: lazy start = instructions {start.Instructions} + tools {start.Tools} = {start.Total} of {start.Budget} ({start.Fraction:P0})");
		output.WriteLine($"all {names.Count} built-in tools loaded = instructions {everything.Instructions} + tools {everything.Tools} = {everything.Total} ({everything.Fraction:P0}); the shell's own definition is {shellTokens} tokens");
		Assert.True(start.Total < start.Budget / 2, $"the lazy start takes {start.Total} of {start.Budget}");
		Assert.Equal(1, start.ToolCount);
		// The measured cause of the overflow: every tool at once does not fit the window.
		Assert.True(everything.Total > everything.Budget, $"all tools loaded take {everything.Total} of {everything.Budget}");
	}

	[Fact]
	public async Task The_shell_is_not_part_of_the_lazy_start_so_dropping_it_changes_nothing()
	{
		await using var withShell = Client(Idle(), shell: true);
		await using var without = Client(Idle(), shell: false);

		Assert.Equal(without.GetContextUsage().Total, withShell.GetContextUsage().Total);
		Assert.DoesNotContain("run_shell_command", ((IAgentToolbox)withShell._services).DescribeCatalog());
	}

	[Fact]
	public async Task A_model_that_asks_find_tools_for_every_name_gets_only_the_first_three_and_is_told_which_were_left()
	{
		AgentClient? holder = null;
		string[]? everyName = null;
		var step = 0;
		var chat = new RoutedChat((messages, options, _) =>
		{
			switch (Interlocked.Increment(ref step))
			{
				case 1:
					return Task.FromResult(RoutedChat.Call("find_tools", new() { ["tools"] = everyName!.Cast<object?>().ToArray() }));
				default:
					return Task.FromResult(RoutedChat.Text("done"));
			}
		});
		await using var client = Client(chat);
		holder = client;
		everyName = [.. AllNames(client)];

		var result = await client.AskAsync("load everything");

		Assert.False(result.IsError);
		Assert.Equal(everyName.Take(3), holder.LoadedTools);
		var answer = chat.Calls.SelectMany(c => c.Messages).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").First();
		Assert.Contains($"Loaded: {string.Join(", ", everyName.Take(3))}.", answer);
		Assert.Contains($"Not loaded: {string.Join(", ", everyName.Skip(3))}.", answer);
		Assert.Contains("At most 3 tools are loaded at a time", answer);
		var last = chat.Calls[^1].Options!.Tools!.Select(t => t.Name).ToList();
		Assert.Equal(4, last.Count);
		Assert.Contains("find_tools", last);
		var usage = client.GetContextUsage();
		Assert.True(usage.Total < usage.Budget, $"{usage.Total} of {usage.Budget}");
	}

	[Fact]
	public async Task On_a_small_window_the_tools_the_user_named_are_loaded_first()
	{
		var asked = new[] { "WebSearch", "WebFetch", "TaskCreate", "TaskUpdate", "Agent", "StartSession" };
		var step = 0;
		var chat = new RoutedChat((_, _, _) => Task.FromResult(Interlocked.Increment(ref step) == 1
			? RoutedChat.Call("find_tools", new() { ["tools"] = asked.Cast<object?>().ToArray() })
			: RoutedChat.Text("done")));
		await using var client = Client(chat);
		await using var sessions = new SessionManager(client);

		await client.AskAsync("Use StartSession to start a session named docs that reads README.md.");

		Assert.Equal(["StartSession", "WebSearch", "WebFetch"], client.LoadedTools);
		Assert.True(BeanCode.Harness.Tools.ToolCatalog.NamedIn("use startsession now", "StartSession"));
		Assert.False(BeanCode.Harness.Tools.ToolCatalog.NamedIn("a StartSessions list", "StartSession"));
	}

	[Fact]
	public async Task Loading_TaskCreate_also_loads_TaskUpdate_so_the_next_message_can_change_a_task()
	{
		var step = 0;
		var chat = new RoutedChat((_, _, _) => Task.FromResult(Interlocked.Increment(ref step) == 1
			? RoutedChat.Call("find_tools", new() { ["tools"] = new object?[] { "TaskCreate" } })
			: RoutedChat.Text("done")));
		await using var client = Client(chat);

		await client.AskAsync("make a task list");

		Assert.Equal(["TaskCreate", "TaskUpdate"], client.LoadedTools);
		var answer = chat.Calls.SelectMany(c => c.Messages).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").First();
		Assert.StartsWith("Loaded: TaskCreate, TaskUpdate.", answer);
	}

	[Fact]
	public async Task A_companion_that_does_not_fit_is_left_out_without_a_word()
	{
		var step = 0;
		var chat = new RoutedChat((_, _, _) => Task.FromResult(Interlocked.Increment(ref step) == 1
			? RoutedChat.Call("find_tools", new() { ["tools"] = new object?[] { "WebSearch", "WebFetch", "TaskCreate" } })
			: RoutedChat.Text("done")));
		await using var client = Client(chat);

		await client.AskAsync("search and plan");

		Assert.Equal(["WebSearch", "WebFetch", "TaskCreate"], client.LoadedTools);
		var answer = chat.Calls.SelectMany(c => c.Messages).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").First();
		Assert.DoesNotContain("TaskUpdate", answer);
	}

	[Fact]
	public async Task A_large_window_still_loads_every_name_at_once()
	{
		var step = 0;
		string[]? names = null;
		var chat = new RoutedChat((_, _, _) => Task.FromResult(Interlocked.Increment(ref step) == 1
			? RoutedChat.Call("find_tools", new() { ["tools"] = names!.Cast<object?>().ToArray() }) : RoutedChat.Text("done")));
		await using var client = Client(chat, apple: false);
		names = [.. AllNames(client)];

		await client.AskAsync("load everything");

		Assert.Equal(names.Length, client.LoadedTools.Count);
	}

	[Fact]
	public async Task Tools_loaded_over_several_calls_stop_when_their_definitions_fill_their_share_of_the_window()
	{
		var step = 0;
		string[][] rounds = [["Agent", "create_agent", "StartSession"], ["SendMessage", "TaskUpdate", "TodoWrite"], ["Read", "Glob", "Grep"]];
		var chat = new RoutedChat((_, _, _) =>
		{
			var n = Interlocked.Increment(ref step);
			return Task.FromResult(n <= rounds.Length ? RoutedChat.Call("find_tools", new() { ["tools"] = rounds[n - 1].Cast<object?>().ToArray() }) : RoutedChat.Text("done"));
		});
		await using var client = Client(chat);
		await using var sessions = new SessionManager(client);

		await client.AskAsync("load");

		var answers = chat.Calls.SelectMany(c => c.Messages).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.Result?.ToString() ?? "").Distinct().ToList();
		Assert.Contains(answers, a => a.StartsWith("Loaded: Agent, create_agent, StartSession.", StringComparison.Ordinal));
		Assert.Contains(answers, a => a.StartsWith("Loaded: SendMessage, TaskUpdate, TodoWrite.", StringComparison.Ordinal));
		var third = answers.First(a => a.Contains("Read", StringComparison.Ordinal) && a.Contains("fill the room", StringComparison.Ordinal));
		Assert.Contains("Not loaded: ", third);
		var usage = client.GetContextUsage();
		Assert.True(usage.Tools <= usage.Budget * 0.5, $"the loaded tools take {usage.Tools} of {usage.Budget}");
	}

	[Fact]
	public async Task A_session_started_on_the_small_model_starts_lazy_with_the_smallest_tool_set()
	{
		await using var rig = new SessionRig((messages, _, _) => Task.FromResult(RoutedChat.Text(RoutedChat.ChildName(messages) is { } n ? "report of " + n : "ok")),
			configure: draft =>
			{
				draft.Runtime = AgentOptions.ForAppleIntelligence();
				draft.Lazy = true;
				draft.Shell = true;
				draft.Executor = new FakeShellExecutor();
			});

		await rig.Manager.StartAsync("reader", "A");
		await rig.Manager.StartAsync("writer", "B", allowEdits: true);
		await rig.Manager.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));

		var calls = rig.Chat.Calls.Where(c => RoutedChat.ChildName(c.Messages) is not null).ToList();
		foreach (var call in calls)
			Assert.Equal(["find_tools"], call.Options!.Tools!.Select(t => t.Name));
		// The tool names the catalog at the end of the instructions offers to load (a group's label may name more than the group holds).
		List<string> catalog(string name)
		{
			var text = calls.First(c => RoutedChat.ChildName(c.Messages) == name).Options!.Instructions!;
			var lines = text[text.IndexOf("Tools you can load:", StringComparison.Ordinal)..].Split('\n').Where(line => line.StartsWith("- ", StringComparison.Ordinal));
			return [.. lines.SelectMany(line => line[(line.IndexOf("): ", StringComparison.Ordinal) + 3)..].Split(", "))];
		}
		var reader = catalog("reader");
		var writer = catalog("writer");
		Assert.Equal(new[] { "Glob", "Grep", "Read", "WebSearch", "WebFetch", "recall", "get_datetime" }.Order(), reader.Order());
		Assert.Equal(new[] { "Glob", "Grep", "Read", "WebSearch", "WebFetch", "recall", "get_datetime", "Write", "Edit" }.Order(), writer.Order());
	}

	[Fact]
	public async Task A_session_started_on_an_ordinary_model_keeps_the_parents_tools()
	{
		await using var rig = new SessionRig((messages, _, _) => Task.FromResult(RoutedChat.Text(RoutedChat.ChildName(messages) is { } n ? "report of " + n : "ok")));

		await rig.Manager.StartAsync("reader", "A");
		await rig.Manager.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));

		var tools = rig.Chat.Calls.First(c => RoutedChat.ChildName(c.Messages) == "reader").Options!.Tools!.Select(t => t.Name).ToList();
		Assert.Contains("Agent", tools);
		Assert.Contains("TaskCreate", tools);
	}
}
