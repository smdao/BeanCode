using System.Runtime.CompilerServices;
using System.Text.Json;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The agent loop of BeanCode.Harness.Core runs every query: the model is called through LlmChat, the tools it asks for run in
/// CoreToolScheduler with the tool's own approval check as the scheduler's permission step, and a model that runs tools itself
/// (Apple Intelligence) never has a tool run twice.
/// </summary>
public class AgentLoopEngineTests
{
	/// <summary>Answers each call with the next scripted reply and writes down the messages it was sent.</summary>
	sealed class ScriptedChat(params Func<ChatOptions?, IList<AIContent>>[] replies) : IChatClient
	{
		int _next;

		public List<List<ChatMessage>> Calls { get; } = [];

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			Calls.Add([.. messages]);
			var reply = replies[Math.Min(_next++, replies.Length - 1)](options);
			await Task.Yield();
			yield return new ChatResponseUpdate(ChatRole.Assistant, reply) { FinishReason = ChatFinishReason.Stop };
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}

	static IList<AIContent> Text(string text) => [new TextContent(text)];

	static IList<AIContent> Call(string id, string name, object arguments) =>
		[new FunctionCallContent(id, name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)))];

	static string NewFolder()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-engine-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(folder, "workspace"));
		return folder;
	}

	static async Task<List<AgentMessage>> RunAsync(AgentClient client, string prompt)
	{
		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync(prompt))
			messages.Add(message);
		return messages;
	}

	static string ResultText(FunctionResultContent result) => result.Result as string ?? JsonSerializer.Serialize(result.Result);

	[Fact]
	public async Task A_tool_call_runs_in_the_scheduler_and_its_result_reaches_the_next_model_call()
	{
		var data = NewFolder();
		try
		{
			await File.WriteAllTextAsync(Path.Combine(data, "workspace", "notes.md"), "hello world");
			var chat = new ScriptedChat(_ => Call("c1", "Read", new { file_path = "notes.md" }), _ => Text("The file says hello world."));
			await using var client = new AgentClient(new AgentClientOptions { ChatClient = chat, DataPath = data, WorkspacePath = Path.Combine(data, "workspace") });

			var messages = await RunAsync(client, "What does notes.md say?");

			var result = Assert.IsType<ResultMessage>(messages[^1]);
			Assert.False(result.IsError, string.Join("; ", result.Errors));
			Assert.Equal("The file says hello world.", result.Result.Trim());
			Assert.Equal(1, result.ToolCalls);
			Assert.Contains(messages.OfType<AssistantMessage>().SelectMany(m => m.Content).OfType<ToolUseBlock>(), b => b.Name == "Read");
			Assert.Equal(2, chat.Calls.Count);
			var toolResult = Assert.Single(chat.Calls[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>());
			Assert.Equal("c1", toolResult.CallId);
			Assert.Contains("hello world", ResultText(toolResult));
		}
		finally
		{
			Directory.Delete(data, true);
		}
	}

	[Fact]
	public async Task A_tool_that_needs_approval_asks_the_host_and_a_refusal_reaches_the_model()
	{
		var data = NewFolder();
		try
		{
			var file = Path.Combine(data, "workspace", "notes.md");
			await File.WriteAllTextAsync(file, "hello world");
			var chat = new ScriptedChat(_ => Call("c1", "Edit", new { file_path = "notes.md", old_string = "hello", new_string = "bye" }), _ => Text("I did not change it."));
			var asked = new List<string>();
			await using var client = new AgentClient(new AgentClientOptions
			{
				ChatClient = chat,
				DataPath = data,
				WorkspacePath = Path.Combine(data, "workspace"),
				CanUseTool = (tool, _, _, _) =>
				{
					asked.Add(tool);
					return Task.FromResult<PermissionResult>(new PermissionResultDeny("Not now."));
				},
			});

			var messages = await RunAsync(client, "Edit notes.md: replace hello with bye");

			var result = Assert.IsType<ResultMessage>(messages[^1]);
			Assert.Equal(["Edit"], asked);
			Assert.Equal("hello world", await File.ReadAllTextAsync(file));
			Assert.Contains(result.PermissionDenials, d => d.ToolName == "Edit");
			var toolResult = Assert.Single(chat.Calls[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>());
			Assert.StartsWith("User declined to run Edit. Not now.", ResultText(toolResult));
		}
		finally
		{
			Directory.Delete(data, true);
		}
	}

	[Fact]
	public async Task An_approved_tool_runs_once()
	{
		var data = NewFolder();
		try
		{
			var file = Path.Combine(data, "workspace", "notes.md");
			await File.WriteAllTextAsync(file, "hello world");
			var chat = new ScriptedChat(_ => Call("c1", "Edit", new { file_path = "notes.md", old_string = "hello", new_string = "bye" }), _ => Text("Done."));
			var asked = 0;
			await using var client = new AgentClient(new AgentClientOptions
			{
				ChatClient = chat,
				DataPath = data,
				WorkspacePath = Path.Combine(data, "workspace"),
				CanUseTool = (_, _, _, _) =>
				{
					asked++;
					return Task.FromResult<PermissionResult>(new PermissionResultAllow());
				},
			});

			var messages = await RunAsync(client, "Edit notes.md: replace hello with bye");

			Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
			Assert.Equal(1, asked);
			Assert.Equal("bye world", await File.ReadAllTextAsync(file));
		}
		finally
		{
			Directory.Delete(data, true);
		}
	}

	[Fact]
	public async Task A_model_that_runs_tools_itself_never_has_them_run_again_by_the_loop()
	{
		var data = NewFolder();
		try
		{
			await File.WriteAllTextAsync(Path.Combine(data, "workspace", "notes.md"), "hello world");
			// Like Apple Intelligence: the model calls the function it was given, then returns the call (informational) with its result.
			var chat = new ScriptedChat(options =>
			{
				var read = options!.Tools!.OfType<AIFunction>().Single(t => t.Name == "Read");
				var output = read.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "notes.md" })).AsTask().GetAwaiter().GetResult();
				return
				[
					new FunctionCallContent("n1", "Read", new Dictionary<string, object?> { ["file_path"] = "notes.md" }) { InformationalOnly = true },
					new FunctionResultContent("n1", output),
					new TextContent("It says hello world."),
				];
			});
			await using var client = new AgentClient(new AgentClientOptions { ChatClient = chat, DataPath = data, WorkspacePath = Path.Combine(data, "workspace") });

			var messages = await RunAsync(client, "What does notes.md say?");

			var result = Assert.IsType<ResultMessage>(messages[^1]);
			Assert.False(result.IsError, string.Join("; ", result.Errors));
			Assert.Equal("It says hello world.", result.Result.Trim());
			Assert.Single(chat.Calls);
			Assert.Single(messages.OfType<AssistantMessage>().SelectMany(m => m.Content).OfType<ToolUseBlock>());
		}
		finally
		{
			Directory.Delete(data, true);
		}
	}

	[Fact]
	public async Task The_conversation_carries_over_to_the_next_query()
	{
		var data = NewFolder();
		try
		{
			var chat = new ScriptedChat(_ => Text("Nice to meet you, An."), _ => Text("Your name is An."));
			await using var client = new AgentClient(new AgentClientOptions { ChatClient = chat, DataPath = data, WorkspacePath = Path.Combine(data, "workspace") });

			await RunAsync(client, "Hi, I am An.");
			var messages = await RunAsync(client, "Who am I?");

			Assert.Equal("Your name is An.", Assert.IsType<ResultMessage>(messages[^1]).Result.Trim());
			var second = chat.Calls[1];
			Assert.Contains(second, m => m.Role == ChatRole.User && m.Text == "Hi, I am An.");
			Assert.Contains(second, m => m.Role == ChatRole.Assistant && m.Text == "Nice to meet you, An.");
			Assert.Equal("Who am I?", second[^1].Text);
		}
		finally
		{
			Directory.Delete(data, true);
		}
	}
}
