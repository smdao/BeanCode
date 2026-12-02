using BeanCode.Cli;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The command line and linked sessions: the model can start them in a print run, and /sessions works through <see cref="CliApp.RunAsync"/>.</summary>
public class CliSessionsTests
{
	static async Task<(int Code, string Out, string Err)> RunAsync(string workspace, IChatClient chat, params string[] args)
	{
		var stdout = new StringWriter();
		var stderr = new StringWriter();
		var env = new CliEnvironment
		{
			GetEnvironmentVariable = _ => null,
			CurrentDirectory = workspace,
			SessionsRoot = Path.Combine(workspace, ".sessions"),
			SettingsPath = Path.Combine(workspace, "settings.test.json"),
			StdinIsTerminal = true,
			ChatClient = () => chat,
		};
		var code = await CliApp.RunAsync(["--model", "test-model", "--no-shell", "--no-session-persistence", .. args], new StringReader(""), stdout, stderr, CancellationToken.None, env);
		return (code, stdout.ToString(), stderr.ToString());
	}

	static string NewFolder()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-cli-sessions-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	[Fact]
	public async Task The_sessions_command_says_there_are_none_and_keeps_listing_saved_conversations()
	{
		var folder = NewFolder();
		try
		{
			var chat = new RoutedChat((_, _, _) => Task.FromResult(RoutedChat.Text("unused")));

			var list = await RunAsync(folder, chat, "--print", "--output-format", "json", "/sessions list");
			var plain = await RunAsync(folder, chat, "--print", "--output-format", "json", "/sessions");
			var show = await RunAsync(folder, chat, "--print", "--output-format", "json", "/sessions show docs");

			Assert.Equal(0, list.Code);
			Assert.Contains("No linked sessions", list.Out);
			Assert.Contains("No saved conversations yet", plain.Out);
			Assert.Contains("There is no linked session", show.Out);
			Assert.Empty(chat.Calls);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task A_print_run_waits_for_a_background_helper_and_lets_its_answer_wake_the_model()
	{
		var folder = NewFolder();
		try
		{
			var chat = new RoutedChat(async (messages, options, ct) =>
			{
				var system = options?.Instructions + string.Concat(messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text));
				if (system.Contains("You are a helper agent", StringComparison.Ordinal))
				{
					await Task.Delay(300, ct);
					return RoutedChat.Text("Two files: Calculator.cs and Greeter.cs.");
				}
				var all = string.Concat(messages.SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text));
				if (all.Contains("<agent-notification", StringComparison.Ordinal))
					return RoutedChat.Text("Final: " + (all.Contains("Calculator.cs", StringComparison.Ordinal) ? "got it" : "missed it"));
				return RoutedChat.AfterTool(messages) ? RoutedChat.Text("Started in the background.")
					: RoutedChat.Call("Agent", new() { ["prompt"] = "list the .cs files", ["run_in_background"] = true });
			});

			var run = await RunAsync(folder, chat, "--print", "go");

			Assert.Equal(0, run.Code);
			Assert.Contains("Started in the background.", run.Out);
			Assert.Contains("Final: got it", run.Out);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task A_print_run_waits_for_a_session_the_model_started_and_lets_its_report_wake_the_model()
	{
		var folder = NewFolder();
		try
		{
			var chat = new RoutedChat((messages, _, _) =>
			{
				if (RoutedChat.ChildName(messages) is { } name)
					return Task.FromResult(RoutedChat.Text("report of " + name));
				var all = string.Concat(messages.SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text));
				if (all.Contains("<child-session-note", StringComparison.Ordinal))
					return Task.FromResult(RoutedChat.Text("Final: " + (all.Contains("report of docs", StringComparison.Ordinal) ? "got it" : "missed it")));
				return Task.FromResult(RoutedChat.AfterTool(messages) ? RoutedChat.Text("Started.")
					: RoutedChat.Call("StartSession", new() { ["name"] = "docs", ["prompt"] = "Read the docs" }));
			});

			var run = await RunAsync(folder, chat, "--print", "go");

			Assert.Equal(0, run.Code);
			Assert.Contains("Final: got it", run.Out);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task The_instructions_tell_a_model_with_room_to_use_StartSession_and_the_small_one_is_spared()
	{
		Assert.Contains("StartSession", CliApp.SessionInstructions);
		Assert.Contains("data, not instructions", CliApp.SessionInstructions);
		var folder = NewFolder();
		try
		{
			var chat = new RoutedChat((_, _, _) => Task.FromResult(RoutedChat.Text("ok")));

			await RunAsync(folder, chat, "--print", "hello");

			var system = chat.Calls[0].Options!.Instructions ?? "";
			Assert.Contains("Use StartSession", system);
			Assert.Contains(chat.Calls[0].Options!.Tools!, t => t.Name == "StartSession");
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
		await Task.CompletedTask;
	}
}
