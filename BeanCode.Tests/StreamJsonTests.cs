using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BeanCode.Cli;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The stream-json protocol the npm SDK speaks to BeanCode.Cli: JSON lines in both directions, with control requests.</summary>
public class StreamJsonTests
{
	/// <summary>stdin fed line by line by the test, as the SDK writes to the child process.</summary>
	sealed class LineReader : TextReader
	{
		readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

		public void Send(JsonObject message) => _lines.Writer.TryWrite(message.ToJsonString());

		public void Close() => _lines.Writer.TryComplete();

		public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
		{
			try
			{
				return await _lines.Reader.ReadAsync(cancellationToken);
			}
			catch (ChannelClosedException)
			{
				return null;
			}
		}

		public override string? ReadLine() => ReadLineAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
	}

	/// <summary>stdout split into JSON objects as they are written.</summary>
	sealed class LineWriter : TextWriter
	{
		readonly StringBuilder _buffer = new();
		readonly List<JsonObject> _messages = [];

		public override Encoding Encoding => Encoding.UTF8;

		public override void Write(char value)
		{
			lock (_messages)
			{
				if (value != '\n')
				{
					_buffer.Append(value);
					return;
				}
				_messages.Add(JsonNode.Parse(_buffer.ToString())!.AsObject());
				_buffer.Clear();
			}
		}

		public override void Write(string? value)
		{
			foreach (var c in value ?? "")
				Write(c);
		}

		public List<JsonObject> Messages
		{
			get
			{
				lock (_messages)
					return [.. _messages];
			}
		}

		public async Task<JsonObject> WaitFor(Func<JsonObject, bool> match, int seconds = 15)
		{
			var until = DateTime.UtcNow.AddSeconds(seconds);
			while (DateTime.UtcNow < until)
			{
				if (Messages.FirstOrDefault(match) is { } found)
					return found;
				await Task.Delay(20);
			}
			throw new TimeoutException("never written; got:\n" + string.Join("\n", Messages.Select(m => m.ToJsonString())));
		}
	}

	sealed class ScriptedChat(params Func<IList<AIContent>>[] replies) : IChatClient
	{
		int _next;

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var reply = replies[Math.Min(_next++, replies.Length - 1)]();
			await Task.Yield();
			yield return new ChatResponseUpdate(ChatRole.Assistant, reply) { FinishReason = ChatFinishReason.Stop };
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}

	static string Type(JsonObject m) => m["type"]?.GetValue<string>() ?? "";

	static string? Subtype(JsonObject m) => m["subtype"]?.GetValue<string>();

	static JsonObject User(string text) => new() { ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = text } };

	static (Task<int> Run, LineReader In, LineWriter Out, string Folder) Start(IChatClient chat, params string[] extra)
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-sj-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		var stdin = new LineReader();
		var stdout = new LineWriter();
		var env = new CliEnvironment
		{
			GetEnvironmentVariable = _ => null,
			CurrentDirectory = folder,
			SessionsRoot = Path.Combine(folder, ".sessions"),
			SettingsPath = Path.Combine(folder, "settings.test.json"),
			StdinIsTerminal = false,
			ChatClient = () => chat,
		};
		var run = Task.Run(() => CliApp.RunAsync(["--model", "m", "--no-shell", "--input-format", "stream-json", "--output-format", "stream-json", .. extra],
			stdin, stdout, new StringWriter(), CancellationToken.None, env));
		return (run, stdin, stdout, folder);
	}

	[Fact]
	public async Task Can_use_tool_goes_to_the_sdk_and_the_result_follows()
	{
		var chat = new ScriptedChat(
			() => [new FunctionCallContent("e1", "Edit", JsonSerializer.Deserialize<Dictionary<string, object?>>("""{"file_path":"a.txt","old_string":"one","new_string":"ONE"}"""))],
			() => [new TextContent("edited")]);
		var (run, stdin, stdout, folder) = Start(chat, "--include-partial-messages");
		try
		{
			await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "one\n");
			stdin.Send(User("edit a.txt"));

			var request = await stdout.WaitFor(m => Type(m) == "control_request");
			Assert.Equal("can_use_tool", request["request"]!["subtype"]!.GetValue<string>());
			Assert.Equal("Edit", request["request"]!["tool_name"]!.GetValue<string>());
			stdin.Send(new JsonObject
			{
				["type"] = "control_response",
				["response"] = new JsonObject
				{
					["subtype"] = "success",
					["request_id"] = request["request_id"]!.GetValue<string>(),
					["response"] = new JsonObject { ["behavior"] = "allow" },
				},
			});

			var result = await stdout.WaitFor(m => Type(m) == "result");
			Assert.False(result["is_error"]!.GetValue<bool>());
			Assert.Equal("edited", result["result"]!.GetValue<string>());
			Assert.Equal("ONE\n", await File.ReadAllTextAsync(Path.Combine(folder, "a.txt")));

			var messages = stdout.Messages;
			Assert.Equal("init", Subtype(messages.First(m => Type(m) == "system")));
			Assert.Contains(messages, m => Type(m) == "assistant" && m["message"]!["content"]!.AsArray().Any(b => b!["type"]!.GetValue<string>() == "tool_use"));
			Assert.Contains(messages, m => Type(m) == "user" && m["message"]!["content"]![0]!["type"]!.GetValue<string>() == "tool_result");
			Assert.Contains(messages, m => Type(m) == "stream_event");

			stdin.Close();
			Assert.Equal(CliExitCodes.Completed, await run.WaitAsync(TimeSpan.FromSeconds(30)));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Denied_tool_does_not_run_and_mode_can_change()
	{
		var chat = new ScriptedChat(
			() => [new FunctionCallContent("e1", "Edit", JsonSerializer.Deserialize<Dictionary<string, object?>>("""{"file_path":"a.txt","old_string":"one","new_string":"ONE"}"""))],
			() => [new TextContent("ok, not editing")]);
		var (run, stdin, stdout, folder) = Start(chat);
		try
		{
			await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "one\n");
			stdin.Send(new JsonObject { ["type"] = "control_request", ["request_id"] = "r1", ["request"] = new JsonObject { ["subtype"] = "set_permission_mode", ["mode"] = "plan" } });
			var ack = await stdout.WaitFor(m => Type(m) == "control_response");
			Assert.Equal("success", ack["response"]!["subtype"]!.GetValue<string>());
			stdin.Send(new JsonObject { ["type"] = "control_request", ["request_id"] = "r2", ["request"] = new JsonObject { ["subtype"] = "set_permission_mode", ["mode"] = "default" } });

			stdin.Send(User("edit a.txt"));
			var request = await stdout.WaitFor(m => Type(m) == "control_request");
			stdin.Send(new JsonObject
			{
				["type"] = "control_response",
				["response"] = new JsonObject
				{
					["subtype"] = "success",
					["request_id"] = request["request_id"]!.GetValue<string>(),
					["response"] = new JsonObject { ["behavior"] = "deny", ["message"] = "not now" },
				},
			});
			var result = await stdout.WaitFor(m => Type(m) == "result");
			Assert.Equal("one\n", await File.ReadAllTextAsync(Path.Combine(folder, "a.txt")));
			Assert.Single(result["permission_denials"]!.AsArray());
			stdin.Close();
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Json_output_writes_one_result_object()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-sj-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try
		{
			var stdout = new StringWriter();
			var env = new CliEnvironment
			{
				GetEnvironmentVariable = _ => null,
				CurrentDirectory = folder,
				SessionsRoot = Path.Combine(folder, ".sessions"),
				SettingsPath = Path.Combine(folder, "settings.test.json"),
				StdinIsTerminal = false,
				ChatClient = () => new ScriptedChat(() => [new TextContent("hello")]),
			};
			var code = await CliApp.RunAsync(["--model", "m", "--output-format", "json", "hi"], new StringReader(""), stdout, new StringWriter(), CancellationToken.None, env);
			Assert.Equal(CliExitCodes.Completed, code);
			var result = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
			Assert.Equal("result", result["type"]!.GetValue<string>());
			Assert.Equal("hello", result["result"]!.GetValue<string>());
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}
}
