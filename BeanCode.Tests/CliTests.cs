using System.Runtime.CompilerServices;
using System.Text.Json;
using BeanCode.Cli;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>BeanCode.Cli runs a prompt through BeanCode.Sdk, like BeanBot.</summary>
public class CliTests
{
	sealed class ScriptedChat(params Func<IList<ChatMessage>, IList<AIContent>>[] replies) : IChatClient
	{
		int _next;

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var reply = replies[Math.Min(_next++, replies.Length - 1)]([.. messages]);
			await Task.Yield();
			yield return new ChatResponseUpdate(ChatRole.Assistant, reply) { FinishReason = ChatFinishReason.Stop };
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}

	static IList<AIContent> Text(string text) => [new TextContent(text)];

	static IList<AIContent> Call(string name, object arguments) =>
		[new FunctionCallContent("c1", name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)))];

	static string LastToolResult(IList<ChatMessage> messages) =>
		messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result?.ToString() ?? "";

	/// <summary>Where a test puts the BeanCode settings file of its run; it does not exist until the test writes it.</summary>
	static string SettingsFile(string workspace) => Path.Combine(workspace, "settings.test.json");

	static Task<(int Code, string Out, string Err)> RunAsync(string workspace, IChatClient? chat, string stdin = "", bool terminal = true, params string[] args) =>
		RunWithVariablesAsync(workspace, chat, new Dictionary<string, string>(), stdin, terminal, args);

	static async Task<(int Code, string Out, string Err)> RunWithVariablesAsync(string workspace, IChatClient? chat, IReadOnlyDictionary<string, string> variables, string stdin = "", bool terminal = true, params string[] args)
	{
		var stdout = new StringWriter();
		var stderr = new StringWriter();
		var env = new CliEnvironment
		{
			GetEnvironmentVariable = name => variables.GetValueOrDefault(name),
			CurrentDirectory = workspace,
			SessionsRoot = Path.Combine(workspace, ".sessions"),
			SettingsPath = SettingsFile(workspace),
			StdinIsTerminal = terminal,
			ChatClient = chat is null ? null : () => chat,
		};
		var code = await CliApp.RunAsync(args, new StringReader(stdin), stdout, stderr, CancellationToken.None, env);
		return (code, stdout.ToString(), stderr.ToString());
	}

	static string NewFolder()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-cli-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	[Fact]
	public async Task Help_and_usage_errors_have_their_exit_codes()
	{
		var folder = NewFolder();
		try
		{
			Assert.Equal(CliExitCodes.Completed, (await RunAsync(folder, null, args: ["--help"])).Code);
			var noModel = await RunAsync(folder, null, args: ["hello"]);
			Assert.Equal(CliExitCodes.Usage, noModel.Code);
			Assert.Contains("no model", noModel.Err);
			var remoteWithoutKey = await RunAsync(folder, null, args: ["--model", "m", "--base-url", "https://api.example.com/v1", "hello"]);
			Assert.Equal(CliExitCodes.Usage, remoteWithoutKey.Code);
			Assert.Equal(CliExitCodes.Usage, (await RunAsync(folder, null, args: ["--model", "m", "--approval-mode", "auto", "hello"])).Code);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	static bool Mentions(IList<ChatMessage> messages, string text) => messages.Any(m => m.Text.Contains(text, StringComparison.Ordinal));

	[Fact]
	public async Task Continue_and_resume_bring_back_the_saved_conversation()
	{
		var folder = NewFolder();
		try
		{
			var first = await RunAsync(folder, new ScriptedChat(_ => Text("noted")), args: ["--model", "m", "My code word is MARIGOLD."]);
			Assert.True(first.Code == CliExitCodes.Completed, first.Err);
			var id = Path.GetFileNameWithoutExtension(Directory.GetFiles(Path.Combine(folder, ".sessions"), "*.jsonl", SearchOption.AllDirectories).Single());

			var seenByContinue = false;
			var viaContinue = await RunAsync(folder, new ScriptedChat(m => { seenByContinue = Mentions(m, "MARIGOLD"); return Text("ok"); }), args: ["--model", "m", "--continue", "Again."]);
			Assert.True(viaContinue.Code == CliExitCodes.Completed, viaContinue.Err);
			Assert.True(seenByContinue);

			var seenByResume = false;
			var viaResume = await RunAsync(folder, new ScriptedChat(m => { seenByResume = Mentions(m, "MARIGOLD"); return Text("ok"); }), args: ["--model", "m", "--resume", id, "Again."]);
			Assert.True(viaResume.Code == CliExitCodes.Completed, viaResume.Err);
			Assert.True(seenByResume);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	static string[] SessionFiles(string folder) =>
		Directory.Exists(Path.Combine(folder, ".sessions")) ? Directory.GetFiles(Path.Combine(folder, ".sessions"), "*.jsonl", SearchOption.AllDirectories) : [];

	[Fact]
	public async Task Resume_without_an_id_lists_the_conversations_and_continues_the_one_picked()
	{
		var folder = NewFolder();
		try
		{
			await RunAsync(folder, new ScriptedChat(_ => Text("noted")), args: ["--model", "m", "My code word is MARIGOLD."]);

			var seen = false;
			var picked = await RunAsync(folder, new ScriptedChat(m => { seen = Mentions(m, "MARIGOLD"); return Text("ok"); }), stdin: "1\n", args: ["--resume", "--model", "m", "Again."]);
			Assert.True(picked.Code == CliExitCodes.Completed, picked.Err);
			Assert.Contains("My code word is MARIGOLD.", picked.Err);
			Assert.True(seen);

			var bad = await RunAsync(folder, new ScriptedChat(_ => Text("x")), stdin: "9\n", args: ["-r", "--model", "m", "Again."]);
			Assert.Equal(CliExitCodes.Usage, bad.Code);

			var nobodyToAsk = await RunAsync(folder, new ScriptedChat(_ => Text("x")), stdin: "", terminal: false, args: ["--model", "m", "--prompt", "Again.", "--resume"]);
			Assert.Equal(CliExitCodes.Usage, nobodyToAsk.Code);
			Assert.Contains("pass --resume <id>", nobodyToAsk.Err);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task Fork_session_continues_under_a_new_id_and_leaves_the_saved_one_alone()
	{
		var folder = NewFolder();
		try
		{
			await RunAsync(folder, new ScriptedChat(_ => Text("noted")), args: ["--model", "m", "My code word is MARIGOLD."]);
			var original = SessionFiles(folder).Single();
			var before = File.ReadAllLines(original).Length;

			var seen = false;
			var forked = await RunAsync(folder, new ScriptedChat(m => { seen = Mentions(m, "MARIGOLD"); return Text("ok"); }), args: ["--model", "m", "--continue", "--fork-session", "Again."]);
			Assert.True(forked.Code == CliExitCodes.Completed, forked.Err);
			Assert.True(seen);
			Assert.Equal(2, SessionFiles(folder).Length);
			Assert.Equal(before, File.ReadAllLines(original).Length);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task No_session_persistence_writes_nothing_and_cannot_be_combined_with_resuming()
	{
		var folder = NewFolder();
		try
		{
			var run = await RunAsync(folder, new ScriptedChat(_ => Text("noted")), args: ["--model", "m", "--no-session-persistence", "Hello."]);
			Assert.True(run.Code == CliExitCodes.Completed, run.Err);
			Assert.Empty(SessionFiles(folder));
			Assert.Equal(CliExitCodes.Usage, (await RunAsync(folder, null, args: ["--model", "m", "--no-session-persistence", "-c", "x"])).Code);
			Assert.Equal(CliExitCodes.Usage, (await RunAsync(folder, null, args: ["--model", "m", "--fork-session", "x"])).Code);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task Resume_and_continue_report_a_missing_conversation_and_reject_each_other()
	{
		var folder = NewFolder();
		try
		{
			var noneToContinue = await RunAsync(folder, new ScriptedChat(_ => Text("x")), args: ["--model", "m", "-c", "hi"]);
			Assert.Equal(CliExitCodes.Usage, noneToContinue.Code);
			Assert.Contains("no saved conversation", noneToContinue.Err);
			var unknownId = await RunAsync(folder, new ScriptedChat(_ => Text("x")), args: ["--model", "m", "--resume", "nope", "hi"]);
			Assert.Equal(CliExitCodes.Usage, unknownId.Code);
			var both = await RunAsync(folder, null, args: ["--model", "m", "--resume", "a", "--continue", "hi"]);
			Assert.Equal(CliExitCodes.Usage, both.Code);
			Assert.Contains("not both", both.Err);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task The_answer_goes_to_stdout_and_the_tool_calls_to_stderr()
	{
		var folder = NewFolder();
		try
		{
			await File.WriteAllTextAsync(Path.Combine(folder, "notes.md"), "hello from the workspace");
			var chat = new ScriptedChat(_ => Call("Read", new { file_path = "notes.md" }), m => Text("It says: " + (LastToolResult(m).Contains("hello from the workspace") ? "hello" : "?")));

			var (code, output, errors) = await RunAsync(folder, chat, args: ["--model", "m", "What does notes.md say?"]);

			Assert.True(code == CliExitCodes.Completed, errors + output);
			Assert.Equal("It says: hello", output.Trim());
			Assert.Contains("> Read", errors);
			Assert.Contains("< ok", errors);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task The_shell_tool_asks_and_runs_in_the_workspace()
	{
		var folder = NewFolder();
		try
		{
			await File.WriteAllTextAsync(Path.Combine(folder, "marker.txt"), "x");
			var command = OperatingSystem.IsWindows() ? "dir /b" : "ls";
			var chat = new ScriptedChat(_ => Call("run_shell_command", new { command }), m => Text(LastToolResult(m).Contains("marker.txt") ? "listed" : "not listed"));

			// The person answers y at the approval prompt.
			var (code, output, errors) = await RunAsync(folder, chat, stdin: "y\n", args: ["--model", "m", "Run ls"]);

			Assert.True(code == CliExitCodes.Completed, errors + output);
			Assert.Equal("listed", output.Trim());
			Assert.Contains("Allow? [y]es", errors);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task With_nobody_to_ask_the_shell_tool_is_declined()
	{
		var folder = NewFolder();
		try
		{
			var chat = new ScriptedChat(_ => Call("run_shell_command", new { command = "echo hi" }), m => Text(LastToolResult(m).Contains("declined", StringComparison.OrdinalIgnoreCase) || LastToolResult(m).Contains("not allowed", StringComparison.OrdinalIgnoreCase) ? "declined" : "ran"));

			var (code, output, errors) = await RunAsync(folder, chat, args: ["--model", "m", "--non-interactive", "Run echo"]);

			Assert.True(code == CliExitCodes.Completed, errors + output);
			Assert.Equal("declined", output.Trim());
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task Yolo_runs_the_shell_tool_without_asking()
	{
		var folder = NewFolder();
		try
		{
			var chat = new ScriptedChat(_ => Call("run_shell_command", new { command = "echo beancode-cli" }), m => Text(LastToolResult(m).Contains("beancode-cli") ? "ran" : "did not run"));

			var (code, output, errors) = await RunAsync(folder, chat, args: ["--model", "m", "--approval-mode", "yolo", "Run echo"]);

			Assert.True(code == CliExitCodes.Completed, errors + output);
			Assert.Equal("ran", output.Trim());
			Assert.DoesNotContain("Allow?", errors);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_coding_request_gets_the_file_writers_whatever_its_wording()
	{
		var folder = NewFolder();
		try
		{
			var file = Path.Combine(folder, "app.txt");
			await File.WriteAllTextAsync(file, "colour = red");
			var chat = new ScriptedChat(_ => Call("Edit", new { file_path = "app.txt", old_string = "red", new_string = "blue" }), _ => Text("Fixed."));

			var (code, output, errors) = await RunAsync(folder, chat, args: ["--model", "m", "--approval-mode", "yolo", "Fix the colour bug"]);

			Assert.True(code == CliExitCodes.Completed, errors + output);
			Assert.Equal("colour = blue", await File.ReadAllTextAsync(file));
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	const string FileServer = """{"provider":"openai-compatible","baseUrl":"http://localhost:5000/v1","model":"file-model","apiKey":"file-key"}""";

	static CliParseResult Parse(string settingsPath, IReadOnlyDictionary<string, string> variables, params string[] args) =>
		CliOptionsParser.Parse(args, name => variables.GetValueOrDefault(name), Path.GetTempPath(), settingsPath);

	static IReadOnlyDictionary<string, string> NoVariables { get; } = new Dictionary<string, string>();

	[Fact]
	public async Task The_model_of_the_settings_file_is_used_when_no_option_and_no_variable_names_one()
	{
		var folder = NewFolder();
		try
		{
			await File.WriteAllTextAsync(SettingsFile(folder), FileServer);

			var (code, output, errors) = await RunAsync(folder, new ScriptedChat(_ => Text("hello")), args: ["--debug", "Hi"]);

			Assert.True(code == CliExitCodes.Completed, errors + output);
			Assert.Contains("Model = file-model", errors);
			Assert.Contains("BaseUrl = http://localhost:5000/v1", errors);
			Assert.DoesNotContain("file-key", errors);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task An_option_beats_a_variable_and_a_variable_beats_the_file_for_each_value()
	{
		var folder = NewFolder();
		try
		{
			var file = SettingsFile(folder);
			await File.WriteAllTextAsync(file, FileServer);
			var variables = new Dictionary<string, string>
			{
				["OPENAI_MODEL"] = "env-model",
				["OPENAI_BASE_URL"] = "http://localhost:6000/v1",
				["OPENAI_API_KEY"] = "env-key",
			};

			var fromFile = Assert.IsType<CliOptions>(Parse(file, NoVariables).Options);
			Assert.Equal(("file-model", "http://localhost:5000/v1", "file-key"), (fromFile.Model, fromFile.BaseUrl, fromFile.ApiKey));

			var fromVariables = Assert.IsType<CliOptions>(Parse(file, variables).Options);
			Assert.Equal(("env-model", "http://localhost:6000/v1", "env-key"), (fromVariables.Model, fromVariables.BaseUrl, fromVariables.ApiKey));

			var fromOptions = Assert.IsType<CliOptions>(Parse(file, variables, "--model", "flag-model", "--base-url", "http://localhost:7000/v1", "--api-key", "flag-key").Options);
			Assert.Equal(("flag-model", "http://localhost:7000/v1", "flag-key"), (fromOptions.Model, fromOptions.BaseUrl, fromOptions.ApiKey));

			// Each value is picked on its own: the model from an option, the server from the file.
			var mixed = Assert.IsType<CliOptions>(Parse(file, NoVariables, "--model", "flag-model").Options);
			Assert.Equal(("flag-model", "http://localhost:5000/v1", "file-key"), (mixed.Model, mixed.BaseUrl, mixed.ApiKey));
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task The_key_of_the_file_is_not_sent_to_another_server_named_by_an_option_or_a_variable()
	{
		var folder = NewFolder();
		try
		{
			var file = SettingsFile(folder);
			await File.WriteAllTextAsync(file, """{"provider":"openai-compatible","baseUrl":"https://api.example.com/v1","model":"m","apiKey":"sk-file-secret"}""");

			var remote = Parse(file, NoVariables, "--base-url", "https://other.example.com/v1");
			Assert.Null(remote.Options);
			Assert.Contains("an API key is required for other.example.com", remote.Error);
			Assert.DoesNotContain("sk-file-secret", remote.Error);

			var fromVariable = Parse(file, new Dictionary<string, string> { ["OPENAI_BASE_URL"] = "https://other.example.com/v1" });
			Assert.Contains("an API key is required for other.example.com", fromVariable.Error);

			var local = Assert.IsType<CliOptions>(Parse(file, NoVariables, "--base-url", "http://localhost:9/v1").Options);
			Assert.Null(local.ApiKey);

			var same = Assert.IsType<CliOptions>(Parse(file, NoVariables, "--base-url", "https://api.example.com/v1/").Options);
			Assert.Equal("sk-file-secret", same.ApiKey);

			var given = Assert.IsType<CliOptions>(Parse(file, NoVariables, "--base-url", "https://other.example.com/v1", "--api-key", "sk-given").Options);
			Assert.Equal("sk-given", given.ApiKey);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_model_from_an_option_makes_it_a_server_run_whatever_the_file_provider_is()
	{
		var folder = NewFolder();
		try
		{
			var file = SettingsFile(folder);
			await File.WriteAllTextAsync(file, """{"provider":"apple-intelligence","baseUrl":"http://ignored:1/v1","model":"ignored"}""");

			var options = Assert.IsType<CliOptions>(Parse(file, NoVariables, "--model", "flag-model").Options);

			Assert.Equal("flag-model", options.Model);
			Assert.Equal(CliOptions.DefaultBaseUrl, options.BaseUrl);
			var noModel = Parse(file, NoVariables);
			Assert.Contains("no model", noModel.Error);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task Without_a_model_anywhere_the_old_error_stays_and_names_the_file()
	{
		var folder = NewFolder();
		try
		{
			var (code, _, errors) = await RunAsync(folder, null, args: ["hello"]);

			Assert.Equal(CliExitCodes.Usage, code);
			Assert.Contains("no model: pass --model or set OPENAI_MODEL", errors);
			Assert.Contains("or set model in " + SettingsFile(folder), errors);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task An_invalid_settings_file_is_an_error_only_when_a_value_would_have_come_from_it()
	{
		var folder = NewFolder();
		try
		{
			var file = SettingsFile(folder);
			await File.WriteAllTextAsync(file, "{ this is not json");

			// Nothing is missing after the options (the key is not needed for a server on this machine): the file is never read.
			var enough = Parse(file, NoVariables, "--model", "m", "--base-url", "http://localhost:5000/v1");
			Assert.NotNull(enough.Options);
			Assert.Null(enough.Error);
			var fromVariables = Parse(file, new Dictionary<string, string> { ["OPENAI_MODEL"] = "m", ["OPENAI_BASE_URL"] = "http://localhost:5000/v1" });
			Assert.NotNull(fromVariables.Options);

			// The base URL is still missing: the file could have given it, so its error is told.
			var missing = Parse(file, NoVariables, "--model", "m");
			Assert.Null(missing.Options);
			Assert.StartsWith("BeanCode settings: " + file + " is not valid JSON", missing.Error);
			Assert.Contains("BeanCode settings:", (await RunAsync(folder, null, args: ["--model", "m", "hello"])).Err);

			// A remote server needs a key; without one the file is read too.
			Assert.Null(Parse(file, NoVariables, "--model", "m", "--base-url", "https://api.example.com/v1").Options);
			Assert.NotNull(Parse(file, NoVariables, "--model", "m", "--base-url", "https://api.example.com/v1", "--api-key", "k").Options);

			// --help never needs it.
			Assert.True(Assert.IsType<CliOptions>(Parse(file, NoVariables, "--help").Options).ShowHelp);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_file_with_a_remote_server_gives_its_key_and_the_key_is_never_printed()
	{
		var folder = NewFolder();
		try
		{
			await File.WriteAllTextAsync(SettingsFile(folder), """{"provider":"openai-compatible","baseUrl":"https://api.example.com/v1","model":"m","apiKey":"sk-secret-from-file"}""");

			var (code, output, errors) = await RunAsync(folder, new ScriptedChat(_ => Text("hello")), args: ["--debug", "Hi"]);

			Assert.True(code == CliExitCodes.Completed, errors + output);
			Assert.Contains("ApiKey = [REDACTED]", errors);
			Assert.DoesNotContain("sk-secret-from-file", errors + output);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public void The_help_names_the_settings_file_and_the_order_of_the_sources()
	{
		var help = CliOptionsParser.HelpText();

		Assert.Contains("settings.json", help);
		Assert.Contains("else its environment variable, else the settings file", help);
	}
}
