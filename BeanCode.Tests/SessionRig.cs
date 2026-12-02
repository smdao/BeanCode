using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;

namespace BeanCode.Tests;

/// <summary>A model that answers each call with what a function says, so parent and linked sessions can share it: the function reads the messages to tell who is asking.</summary>
internal sealed class RoutedChat(Func<List<ChatMessage>, ChatOptions?, CancellationToken, Task<IList<AIContent>>> reply) : IChatClient
{
	readonly object _gate = new();
	readonly List<(List<ChatMessage> Messages, ChatOptions? Options)> _calls = [];

	/// <summary>Every model call so far: the messages and the options (the tools) it got.</summary>
	public IReadOnlyList<(List<ChatMessage> Messages, ChatOptions? Options)> Calls
	{
		get
		{
			lock (_gate)
				return [.. _calls];
		}
	}

	public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
		throw new NotSupportedException();

	public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
		[EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		var list = messages.ToList();
		lock (_gate)
			_calls.Add((list, options));
		var contents = await reply(list, options, cancellationToken).ConfigureAwait(false);
		yield return new ChatResponseUpdate(ChatRole.Assistant, contents) { FinishReason = ChatFinishReason.Stop };
	}

	public object? GetService(Type serviceType, object? serviceKey = null) => null;

	public void Dispose()
	{
	}

	/// <summary>The task of a linked session's first message ("Task: ..."), or null when the call is not a linked session's.</summary>
	public static string? ChildTask(List<ChatMessage> messages)
	{
		var first = messages.FirstOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
		var at = first.IndexOf("Task: ", StringComparison.Ordinal);
		return first.StartsWith("You are the linked session", StringComparison.Ordinal) && at >= 0 ? first[(at + 6)..].Trim() : null;
	}

	/// <summary>The name of the linked session that makes the call (from its first message), or null for the parent.</summary>
	public static string? ChildName(List<ChatMessage> messages)
	{
		var first = messages.FirstOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
		const string prefix = "You are the linked session '";
		return first.StartsWith(prefix, StringComparison.Ordinal) ? first[prefix.Length..first.IndexOf('\'', prefix.Length)] : null;
	}

	/// <summary>True when the last message of the call is a tool result (the model is asked to go on after a tool).</summary>
	public static bool AfterTool(List<ChatMessage> messages) => messages[^1].Contents.OfType<FunctionResultContent>().Any();

	public static IList<AIContent> Text(string text) => [new TextContent(text)];

	public static IList<AIContent> Call(string tool, Dictionary<string, object?> arguments) => [new FunctionCallContent(Guid.NewGuid().ToString("N")[..8], tool, arguments)];
}

/// <summary>A parent client with a session manager on a temp folder, and what is needed to clean up.</summary>
internal sealed class SessionRig : IAsyncDisposable
{
	public string Folder { get; } = Path.Combine(Path.GetTempPath(), "beancode-linked-test-" + Guid.NewGuid().ToString("N"));

	public AgentClient Parent { get; }

	public SessionManager Manager { get; }

	public RoutedChat Chat { get; }

	public SessionRig(Func<List<ChatMessage>, ChatOptions?, CancellationToken, Task<IList<AIContent>>> reply, SessionManagerOptions? options = null, Action<AgentClientOptionsDraft>? configure = null)
	{
		Directory.CreateDirectory(Path.Combine(Folder, "w"));
		Chat = new RoutedChat(reply);
		var draft = new AgentClientOptionsDraft { Chat = Chat, Folder = Folder };
		configure?.Invoke(draft);
		Parent = new AgentClient(draft.Build());
		Manager = new SessionManager(Parent, options);
	}

	public async ValueTask DisposeAsync()
	{
		await Parent.DisposeAsync();
		try
		{
			Directory.Delete(Folder, true);
		}
		catch (IOException)
		{
		}
	}
}

/// <summary>The options a test changes; the rest is the same everywhere: no model server, a temp folder, nothing saved to the user's folders.</summary>
internal sealed class AgentClientOptionsDraft
{
	public IChatClient Chat { get; set; } = null!;
	public string Folder { get; set; } = "";
	public PermissionMode Mode { get; set; } = PermissionMode.BypassPermissions;
	public CanUseToolCallback? CanUseTool { get; set; }
	public bool Lazy { get; set; }
	public bool Shell { get; set; }
	public FakeShellExecutor? Executor { get; set; }
	public AgentOptions? Runtime { get; set; } = AgentOptions.ForOpenAICompatible(routeToolsByRequest: false);
	public SessionStore? Store { get; set; }
	public ModelPricing? Pricing { get; set; }
	public IReadOnlyCollection<string>? Tools { get; set; }
	public IReadOnlyCollection<string>? AllowedTools { get; set; }

	public AgentClientOptions Build() => new()
	{
		ChatClient = Chat,
		DataPath = Folder,
		WorkspacePath = Path.Combine(Folder, "w"),
		PermissionMode = Mode,
		CanUseTool = CanUseTool,
		LazyToolLoading = Lazy,
		ShellCommands = Shell,
		ShellExecutor = Executor,
		Runtime = Runtime,
		SessionStore = Store,
		PersistSessions = Store is not null,
		Pricing = Pricing,
		Tools = Tools,
		AllowedTools = AllowedTools,
	};
}
