using System.Text.Json;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A tool of an in-process server can answer with text and pictures (<see cref="ToolResultWithImages"/>), a screenshot for example. The model gets the text as the tool result and the pictures as one user
/// message after all the results of the round, in the order of the calls, when <see cref="AgentClientOptions.ToolImages"/> is on; the text goes through the cut and the wrapping as any result does, a failed call
/// sends no picture, and the saved conversation holds no bytes of a picture.
/// </summary>
public class ToolImageTests : IDisposable
{
	// Distinctive bytes: their base64 text is what must never appear in a session file or in the text of a result.
	static readonly byte[] PngA = [.. Enumerable.Range(0, 96).Select(i => (byte)(0x89 ^ (i * 7)))];
	static readonly byte[] PngB = [.. Enumerable.Range(0, 80).Select(i => (byte)(0x42 ^ (i * 11)))];

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-toolimage-test-" + Guid.NewGuid().ToString("N"));
	readonly SessionStore _store;

	public ToolImageTests()
	{
		Directory.CreateDirectory(_folder);
		_store = new SessionStore(Path.Combine(_folder, "sessions"));
	}

	public void Dispose() => Directory.Delete(_folder, true);

	/// <summary>A function of an in-process server that answers with what the test gives: a <see cref="ToolResultWithImages"/>, a string, or a failure.</summary>
	sealed class Shot(string name, Func<AIFunctionArguments, object?> answer) : AIFunction
	{
		public override string Name => name;

		public override string Description => "Takes a picture.";

		public override JsonElement JsonSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{"app":{"type":"string"}}}""").RootElement.Clone();

		protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => new(answer(arguments));
	}

	static ToolImage Picture(byte[] bytes, string description = "screenshot of Notes", int? tokens = null) => new(bytes, "image/png", description, tokens);

	static Shot Screenshot(string name = "screenshot", string text = "Took it.", params ToolImage[] images) => new(name, _ => new ToolResultWithImages(text, images));

	static IList<AIContent> Call(string id, string name) => [new FunctionCallContent(id, name, new Dictionary<string, object?>())];

	static IList<AIContent> Calls(params (string Id, string Name)[] calls) => [.. calls.Select(call => (AIContent)new FunctionCallContent(call.Id, call.Name, new Dictionary<string, object?>()))];

	static IList<AIContent> Text(string text) => [new TextContent(text)];

	AgentClient NewClient(ScriptedModelChat chat, AIFunction[] tools, bool toolImages = true, AgentOptions? runtime = null) => new(new AgentClientOptions
	{
		Runtime = runtime,
		ChatClient = chat,
		DataPath = _folder,
		WorkspacePath = Path.Combine(_folder, "w"),
		SessionStore = _store,
		PermissionMode = PermissionMode.BypassPermissions,
		McpServers = new Dictionary<string, McpServerConfig> { ["shots"] = new McpSdkServer(tools) },
		ToolImages = toolImages,
	});

	static async Task<List<AgentMessage>> QueryAsync(AgentClient client, string prompt)
	{
		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync(prompt))
			messages.Add(message);
		return messages;
	}

	/// <summary>The messages of the model call after the tool ran: what follows the assistant message that holds the calls.</summary>
	static List<ChatMessage> AfterTheCalls(ScriptedModelChat chat, int call = 1)
	{
		var messages = chat.Calls[call];
		var at = messages.FindLastIndex(m => m.Role == ChatRole.Assistant && m.Contents.OfType<FunctionCallContent>().Any());
		Assert.True(at >= 0, "the call of the model holds no tool call");
		return messages[(at + 1)..];
	}

	static string ResultText(ChatMessage tool, string callId) => ChatText(Assert.Single(tool.Contents.OfType<FunctionResultContent>(), r => r.CallId == callId));

	static string ChatText(FunctionResultContent result) => result.Result as string ?? JsonSerializer.Serialize(result.Result);

	string SessionText(AgentClient client) => File.ReadAllText(Path.Combine(_store.Folder, client.SessionId + ".jsonl"));

	[Fact]
	public async Task The_model_sees_the_tool_result_as_text_and_then_a_user_message_with_the_picture_and_nothing_else()
	{
		var chat = new ScriptedModelChat(_ => Call("c1", "mcp__shots__screenshot"), _ => Text("It is Notes."));
		await using var client = NewClient(chat, [Screenshot(images: Picture(PngA, "screenshot of Notes", 1200))]);

		var messages = await QueryAsync(client, "Look at Notes");

		Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
		Assert.Equal(2, chat.Calls.Count);
		var after = AfterTheCalls(chat);
		Assert.Equal([ChatRole.Tool, ChatRole.User], after.Select(m => m.Role));
		Assert.Contains("Took it.", ResultText(after[0], "c1"));
		Assert.Empty(after[0].Contents.OfType<DataContent>());
		var data = Assert.Single(after[1].Contents);
		var picture = Assert.IsType<DataContent>(data);
		Assert.Equal("image/png", picture.MediaType);
		Assert.Equal(PngA, picture.Data.ToArray());
		Assert.Equal("screenshot of Notes", picture.AdditionalProperties!["toolImage"]);
		Assert.Equal(1200, picture.AdditionalProperties["toolImageTokens"]);
		Assert.Equal("It is Notes.", Assert.IsType<ResultMessage>(messages[^1]).Result.Trim());
	}

	[Fact]
	public async Task With_ToolImages_off_the_model_gets_the_text_of_the_result_and_no_picture()
	{
		var chat = new ScriptedModelChat(_ => Call("c1", "mcp__shots__screenshot"), _ => Text("I cannot see it."));
		await using var client = NewClient(chat, [Screenshot(images: Picture(PngA))], toolImages: false);

		await QueryAsync(client, "Look at Notes");

		var after = AfterTheCalls(chat);
		Assert.Equal([ChatRole.Tool], after.Select(m => m.Role));
		Assert.Contains("Took it.", ResultText(after[0], "c1"));
		Assert.DoesNotContain(chat.Calls.SelectMany(call => call).SelectMany(m => m.Contents), content => content is DataContent);
	}

	[Fact]
	public async Task Two_calls_of_one_round_give_both_results_and_then_one_user_message_with_both_pictures_in_the_order_of_the_calls()
	{
		var chat = new ScriptedModelChat(_ => Calls(("a", "mcp__shots__first"), ("b", "mcp__shots__second")), _ => Text("Two pictures."));
		await using var client = NewClient(chat, [Screenshot("first", "One.", Picture(PngA, "first")), Screenshot("second", "Two.", Picture(PngB, "second"))]);

		await QueryAsync(client, "Look twice");

		var after = AfterTheCalls(chat);
		Assert.Equal([ChatRole.Tool, ChatRole.User], after.Select(m => m.Role));
		Assert.Equal(["a", "b"], after[0].Contents.OfType<FunctionResultContent>().Select(r => r.CallId));
		Assert.Contains("One.", ResultText(after[0], "a"));
		Assert.Contains("Two.", ResultText(after[0], "b"));
		Assert.Equal([PngA, PngB], after[1].Contents.OfType<DataContent>().Select(d => d.Data.ToArray()));
		Assert.Equal(["first", "second"], after[1].Contents.OfType<DataContent>().Select(d => (string)d.AdditionalProperties!["toolImage"]!));
	}

	[Fact]
	public async Task A_call_with_two_pictures_gives_both_in_one_user_message_and_a_tool_with_no_picture_next_to_it_adds_none()
	{
		var chat = new ScriptedModelChat(_ => Calls(("a", "mcp__shots__both"), ("b", "mcp__shots__plain")), _ => Text("Done."));
		await using var client = NewClient(chat, [Screenshot("both", "Two.", Picture(PngA, "left"), Picture(PngB, "right")), new Shot("plain", _ => "Just text.")]);

		await QueryAsync(client, "Go");

		var after = AfterTheCalls(chat);
		Assert.Equal([ChatRole.Tool, ChatRole.User], after.Select(m => m.Role));
		Assert.Equal([PngA, PngB], after[1].Contents.OfType<DataContent>().Select(d => d.Data.ToArray()));
		Assert.Contains("Just text.", ResultText(after[0], "b"));
	}

	[Fact]
	public async Task A_tool_that_returns_a_plain_string_is_as_it_was_and_no_user_message_follows()
	{
		var chat = new ScriptedModelChat(_ => Call("c1", "mcp__shots__plain"), _ => Text("Done."));
		await using var client = NewClient(chat, [new Shot("plain", _ => "Just text.")]);

		await QueryAsync(client, "Go");

		var after = AfterTheCalls(chat);
		Assert.Equal([ChatRole.Tool], after.Select(m => m.Role));
		var text = ResultText(after[0], "c1");
		Assert.StartsWith("<untrusted_content>", text);
		Assert.Contains("Just text.", text);
	}

	[Fact]
	public async Task The_text_is_cut_and_wrapped_as_any_result_is_and_the_picture_is_not_touched_and_its_bytes_are_not_in_the_text()
	{
		var chat = new ScriptedModelChat(_ => Call("c1", "mcp__shots__screenshot"), _ => Text("Done."));
		await using var client = NewClient(chat, [Screenshot(text: new string('x', 6000), images: Picture(PngA))]);

		await QueryAsync(client, "Go");

		var after = AfterTheCalls(chat);
		var text = ResultText(after[0], "c1");
		Assert.StartsWith("<untrusted_content>", text);
		Assert.Contains("[truncated,", text);
		Assert.True(text.Length < 5000, $"the text has {text.Length} characters");
		Assert.DoesNotContain(Convert.ToBase64String(PngA), text);
		Assert.Equal(PngA, Assert.Single(after[1].Contents.OfType<DataContent>()).Data.ToArray());
	}

	[Fact]
	public async Task A_tool_that_fails_sends_no_picture_whether_it_says_so_in_its_text_or_throws()
	{
		var chat = new ScriptedModelChat(_ => Calls(("a", "mcp__shots__says"), ("b", "mcp__shots__throws")), _ => Text("Both failed."));
		await using var client = NewClient(chat,
		[
			new Shot("says", _ => new ToolResultWithImages("Error: the window is gone.", [Picture(PngA)])),
			new Shot("throws", _ => throw new InvalidOperationException("boom")),
		]);

		await QueryAsync(client, "Go");

		var after = AfterTheCalls(chat);
		Assert.Equal([ChatRole.Tool], after.Select(m => m.Role));
		Assert.Contains("the window is gone.", ResultText(after[0], "a"));
		Assert.Contains("boom", ResultText(after[0], "b"));
	}

	[Fact]
	public async Task The_session_file_and_the_transcript_hold_no_bytes_of_a_picture_and_no_empty_message_for_it()
	{
		var chat = new ScriptedModelChat(_ => Call("c1", "mcp__shots__screenshot"), _ => Text("It is Notes."));
		await using var client = NewClient(chat, [Screenshot(images: Picture(PngA))]);

		await QueryAsync(client, "Look at Notes");

		var saved = SessionText(client);
		Assert.DoesNotContain(Convert.ToBase64String(PngA), saved);
		Assert.Equal(["user", "assistant"], client.Transcript.Select(m => m.Role));
		Assert.All(client.Transcript, m => Assert.False(string.IsNullOrWhiteSpace(m.Text)));
	}

	[Fact]
	public async Task The_picture_stays_in_the_conversation_after_the_tool_result_when_the_same_client_is_asked_again()
	{
		var chat = new ScriptedModelChat(_ => Call("c1", "mcp__shots__screenshot"), _ => Text("It is Notes."), _ => Text("Still Notes."));
		await using var client = NewClient(chat, [Screenshot(images: Picture(PngA))]);

		await QueryAsync(client, "Look at Notes");
		await QueryAsync(client, "And now?");

		var third = chat.Calls[2];
		var at = third.FindIndex(m => m.Role == ChatRole.Tool);
		Assert.True(at > 0);
		var picture = Assert.IsType<DataContent>(Assert.Single(third[at + 1].Contents));
		Assert.Equal(ChatRole.User, third[at + 1].Role);
		Assert.Equal(PngA, picture.Data.ToArray());
		Assert.Equal("screenshot of Notes", picture.AdditionalProperties!["toolImage"]);
		Assert.Equal(ChatRole.Assistant, third[at + 2].Role);
		Assert.Equal("And now?", third[^1].Text);
	}

	[Fact]
	public async Task A_model_that_runs_the_tool_itself_gets_the_text_only()
	{
		object? output = null;
		var chat = new ScriptedModelChat(options =>
		{
			var function = options!.Tools!.OfType<AIFunction>().Single(t => t.Name == "mcp__shots__screenshot");
			output = function.InvokeAsync(new AIFunctionArguments()).AsTask().GetAwaiter().GetResult();
			return [new FunctionCallContent("n1", "mcp__shots__screenshot", new Dictionary<string, object?>()) { InformationalOnly = true }, new FunctionResultContent("n1", output), new TextContent("Done.")];
		});
		await using var client = NewClient(chat, [Screenshot(images: Picture(PngA))]);

		await QueryAsync(client, "Look at Notes");

		Assert.Contains("Took it.", Assert.IsType<string>(output));
		Assert.Single(chat.Calls);
	}

	[Fact]
	public async Task When_the_window_is_full_in_the_middle_of_a_turn_the_question_is_kept_though_the_last_message_is_a_message_of_pictures()
	{
		var chat = new ScriptedModelChat(_ => Call("a", "mcp__shots__screenshot"), _ => Call("b", "mcp__shots__screenshot"), _ => Text("Done."));
		await using var client = NewClient(chat, [Screenshot(text: new string('x', 3000), images: Picture(PngA))], runtime: new AgentOptions { ContextTokens = 300, CompactAt = 0.1 });

		var messages = await QueryAsync(client, "Look twice");

		Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
		Assert.Equal(3, chat.Calls.Count);
		var third = chat.Calls[2];
		Assert.Equal(ChatRole.User, third[0].Role);
		Assert.Equal("Look twice", third[0].Text);
		Assert.Equal(ChatRole.User, third[^1].Role);
		Assert.IsType<DataContent>(Assert.Single(third[^1].Contents));
	}
}
