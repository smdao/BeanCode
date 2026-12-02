using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A model that runs its tools inside its own call (Apple Intelligence) never hands them back to the agent loop. The Agent Swarm adapter relies on
/// two facts, kept here as tests: such a call is still reported in the stream (a <see cref="ToolUseBlock"/> and a <see cref="ToolResultBlock"/>), and it is
/// still held to the permission mode, because the approval lives in the tool itself and not in the loop.
/// </summary>
public class ToolsCalledByTheModelTests
{
	const string ShellName = "run_shell_command";
	const string OriginalText = "hello world";
	const string NewText = "changed";

	/// <summary>What one scripted turn left behind.</summary>
	/// <param name="Asked">The tools <c>CanUseTool</c> was asked about, in order.</param>
	/// <param name="ShellRuns">How many commands reached the fake shell executor.</param>
	/// <param name="NotesText">The text of the file the Write call aimed at afterwards, or null when there is no such file.</param>
	/// <param name="ModelCalls">How many times the model was called (a call the loop ran again would add one).</param>
	sealed record Outcome(List<AgentMessage> Messages, IReadOnlyList<string> Asked, int ShellRuns, string? NotesText, int ModelCalls)
	{
		public ToolUseBlock ToolUse => Assert.Single(Messages.OfType<AssistantMessage>().SelectMany(m => m.Content).OfType<ToolUseBlock>());

		public ToolResultBlock ToolResult => Assert.Single(Messages.OfType<UserMessage>().SelectMany(m => m.Content).OfType<ToolResultBlock>());
	}

	/// <summary>
	/// Runs one prompt against a model that calls <paramref name="tool"/> itself inside its single call. <paramref name="targetFile"/> is the file a Write
	/// call aims at; it exists first with <see cref="OriginalText"/> when <paramref name="targetExists"/>.
	/// </summary>
	static async Task<Outcome> RunAsync(string prompt, string tool, Dictionary<string, object?> arguments, PermissionMode mode, bool allow = true,
		string targetFile = "notes.md", bool targetExists = true)
	{
		var data = Path.Combine(Path.GetTempPath(), "beancode-self-call-test-" + Guid.NewGuid().ToString("N"));
		var workspace = Path.Combine(data, "workspace");
		Directory.CreateDirectory(workspace);
		try
		{
			var file = Path.Combine(workspace, targetFile);
			if (targetExists)
				await File.WriteAllTextAsync(file, OriginalText);
			var executor = new FakeShellExecutor();
			var asked = new List<string>();
			// Like Apple Intelligence: the model calls the function it was given, then returns the call (informational) with its result.
			var chat = new ScriptedModelChat(options =>
			{
				var function = options!.Tools!.OfType<AIFunction>().Single(t => t.Name == tool);
				var output = function.InvokeAsync(new AIFunctionArguments(arguments)).AsTask().GetAwaiter().GetResult();
				return
				[
					new FunctionCallContent("n1", tool, arguments) { InformationalOnly = true },
					new FunctionResultContent("n1", output),
					new TextContent("Done."),
				];
			});
			await using var client = new AgentClient(new AgentClientOptions
			{
				ChatClient = chat,
				DataPath = data,
				WorkspacePath = workspace,
				ShellCommands = true,
				ShellExecutor = executor,
				PermissionMode = mode,
				CanUseTool = (name, _, _, _) =>
				{
					lock (asked)
						asked.Add(name);
					return Task.FromResult<PermissionResult>(allow ? new PermissionResultAllow() : new PermissionResultDeny("Not now."));
				},
			});

			var messages = new List<AgentMessage>();
			await foreach (var message in client.QueryAsync(prompt))
				messages.Add(message);

			var result = Assert.IsType<ResultMessage>(messages[^1]);
			Assert.False(result.IsError, string.Join("; ", result.Errors));
			return new Outcome(messages, [.. asked], executor.Requests.Count, File.Exists(file) ? await File.ReadAllTextAsync(file) : null, chat.Calls.Count);
		}
		finally
		{
			Directory.Delete(data, true);
		}
	}

	static Task<Outcome> OverwriteAsync(PermissionMode mode, bool allow = true) =>
		RunAsync("Overwrite notes.md with: changed", "Write", new() { ["file_path"] = "notes.md", ["content"] = NewText }, mode, allow);

	static Task<Outcome> CreateAsync(PermissionMode mode) =>
		RunAsync("Create created.md with: changed", "Write", new() { ["file_path"] = "created.md", ["content"] = NewText }, mode, targetFile: "created.md", targetExists: false);

	static Task<Outcome> ShellAsync(PermissionMode mode, bool allow = true) =>
		RunAsync("Run echo hi", ShellName, new() { ["command"] = "echo hi" }, mode, allow);

	/// <summary>The call is in the stream once, with its result, and the loop did not run it again.</summary>
	static void AssertReported(Outcome outcome, string tool)
	{
		Assert.Equal(tool, outcome.ToolUse.Name);
		Assert.Equal(tool, outcome.ToolResult.ToolName);
		Assert.Equal(outcome.ToolUse.Id, outcome.ToolResult.ToolUseId);
		Assert.Equal(1, outcome.ModelCalls);
	}

	[Fact]
	public async Task Overwriting_a_file_in_Default_mode_asks_once_and_runs_when_allowed()
	{
		var outcome = await OverwriteAsync(PermissionMode.Default);

		AssertReported(outcome, "Write");
		Assert.Equal(["Write"], outcome.Asked);
		Assert.Equal(NewText, outcome.NotesText);
		Assert.False(outcome.ToolResult.IsError);
		Assert.False(outcome.ToolResult.Declined);
	}

	[Fact]
	public async Task Overwriting_a_file_in_Default_mode_is_declined_when_the_user_denies_it()
	{
		var outcome = await OverwriteAsync(PermissionMode.Default, allow: false);

		AssertReported(outcome, "Write");
		Assert.Equal(["Write"], outcome.Asked);
		Assert.Equal(OriginalText, outcome.NotesText);
		Assert.True(outcome.ToolResult.Declined);
		Assert.True(outcome.ToolResult.IsError);
	}

	[Fact]
	public async Task A_not_yet_answer_keeps_the_file_when_the_model_then_appends_instead()
	{
		const string NotYet = "The user is being asked. End your turn.";
		var data = Path.Combine(Path.GetTempPath(), "beancode-self-call-test-" + Guid.NewGuid().ToString("N"));
		var workspace = Directory.CreateDirectory(Path.Combine(data, "workspace")).FullName;
		try
		{
			var file = Path.Combine(workspace, "notes.md");
			await File.WriteAllTextAsync(file, OriginalText);
			var asked = new List<string>();
			var results = new List<string?>();
			var chat = new ScriptedModelChat(options =>
			{
				var write = options!.Tools!.OfType<AIFunction>().Single(t => t.Name == "Write");
				foreach (var mode in new[] { "overwrite", "append" })
				{
					var arguments = new AIFunctionArguments { ["file_path"] = "notes.md", ["content"] = NewText, ["mode"] = mode };
					results.Add(write.InvokeAsync(arguments).AsTask().GetAwaiter().GetResult()?.ToString());
				}

				return [new TextContent("Done.")];
			});
			await using var client = new AgentClient(new AgentClientOptions
			{
				ChatClient = chat,
				DataPath = data,
				WorkspacePath = workspace,
				PermissionMode = PermissionMode.Default,
				CanUseTool = (_, _, context, _) =>
				{
					asked.Add(context.Title);
					return Task.FromResult<PermissionResult>(new PermissionResultDeny(NotYet, Verbatim: true));
				},
			});

			await foreach (var _ in client.QueryAsync("Overwrite notes.md with: changed"))
			{
			}

			Assert.Equal(OriginalText, await File.ReadAllTextAsync(file));
			Assert.Equal(["Overwrite file?", "Append to file?"], asked);
			Assert.Equal(["Error: " + NotYet, "Error: " + NotYet], results);
		}
		finally
		{
			Directory.Delete(data, true);
		}
	}

	[Theory]
	[InlineData(PermissionMode.AcceptEdits)]
	[InlineData(PermissionMode.BypassPermissions)]
	public async Task Overwriting_a_file_runs_without_asking_when_the_mode_accepts_edits(PermissionMode mode)
	{
		var outcome = await OverwriteAsync(mode, allow: false);

		AssertReported(outcome, "Write");
		Assert.Empty(outcome.Asked);
		Assert.Equal(NewText, outcome.NotesText);
		Assert.False(outcome.ToolResult.IsError);
	}

	[Fact]
	public async Task Overwriting_a_file_in_Plan_mode_is_blocked_without_asking()
	{
		var outcome = await OverwriteAsync(PermissionMode.Plan);

		AssertReported(outcome, "Write");
		Assert.Empty(outcome.Asked);
		Assert.Equal(OriginalText, outcome.NotesText);
		Assert.True(outcome.ToolResult.IsError);
		Assert.False(outcome.ToolResult.Declined);
		Assert.Contains("plan mode", outcome.ToolResult.Error);
	}

	[Fact]
	public async Task Creating_a_new_file_in_Default_mode_does_not_ask()
	{
		var outcome = await CreateAsync(PermissionMode.Default);

		AssertReported(outcome, "Write");
		Assert.Empty(outcome.Asked);
		Assert.Equal(NewText, outcome.NotesText);
		Assert.False(outcome.ToolResult.IsError);
	}

	[Fact]
	public async Task Creating_a_new_file_in_Plan_mode_is_blocked_without_asking()
	{
		var outcome = await CreateAsync(PermissionMode.Plan);

		AssertReported(outcome, "Write");
		Assert.Empty(outcome.Asked);
		Assert.Null(outcome.NotesText);
		Assert.True(outcome.ToolResult.IsError);
	}

	[Fact]
	public async Task A_shell_command_in_Default_mode_asks_once_and_runs_when_allowed()
	{
		var outcome = await ShellAsync(PermissionMode.Default);

		AssertReported(outcome, ShellName);
		Assert.Equal([ShellName], outcome.Asked);
		Assert.Equal(1, outcome.ShellRuns);
		Assert.False(outcome.ToolResult.IsError);
	}

	[Fact]
	public async Task A_shell_command_in_Default_mode_never_reaches_the_executor_when_the_user_denies_it()
	{
		var outcome = await ShellAsync(PermissionMode.Default, allow: false);

		AssertReported(outcome, ShellName);
		Assert.Equal([ShellName], outcome.Asked);
		Assert.Equal(0, outcome.ShellRuns);
		Assert.True(outcome.ToolResult.Declined);
	}

	[Fact]
	public async Task A_shell_command_still_asks_when_the_mode_only_accepts_edits()
	{
		var outcome = await ShellAsync(PermissionMode.AcceptEdits);

		AssertReported(outcome, ShellName);
		Assert.Equal([ShellName], outcome.Asked);
		Assert.Equal(1, outcome.ShellRuns);
	}

	[Fact]
	public async Task A_shell_command_runs_without_asking_when_permissions_are_bypassed()
	{
		var outcome = await ShellAsync(PermissionMode.BypassPermissions, allow: false);

		AssertReported(outcome, ShellName);
		Assert.Empty(outcome.Asked);
		Assert.Equal(1, outcome.ShellRuns);
		Assert.False(outcome.ToolResult.IsError);
	}

	[Fact]
	public async Task A_shell_command_in_Plan_mode_is_blocked_without_asking()
	{
		var outcome = await ShellAsync(PermissionMode.Plan);

		AssertReported(outcome, ShellName);
		Assert.Empty(outcome.Asked);
		Assert.Equal(0, outcome.ShellRuns);
		Assert.True(outcome.ToolResult.IsError);
		Assert.Contains("plan mode", outcome.ToolResult.Error);
	}
}
