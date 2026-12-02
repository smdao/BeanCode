using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace BeanCode.Tests;

/// <summary>A chat client that must not be called: for tests that only use the memory, the tools and the commands.</summary>
internal sealed class NoModelChat : IChatClient
{
	public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("The model should not be called.");

	public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("The model should not be called.");

	public object? GetService(Type serviceType, object? serviceKey = null) => null;

	public void Dispose()
	{
	}
}

/// <summary>A chat client that answers with a fixed text and writes down the system prompt and the tools of every call.</summary>
internal sealed class RecordingChat(string answer = "Fine.") : IChatClient
{
	readonly object _gate = new();
	readonly List<string?> _instructions = [];
	readonly List<List<string>> _tools = [];

	/// <summary>The system prompt of each model call, in order.</summary>
	public IReadOnlyList<string?> Instructions
	{
		get
		{
			lock (_gate)
				return [.. _instructions];
		}
	}

	/// <summary>The tool names offered in each model call, in order.</summary>
	public IReadOnlyList<IReadOnlyList<string>> Tools
	{
		get
		{
			lock (_gate)
				return [.. _tools.Select(t => (IReadOnlyList<string>)[.. t])];
		}
	}

	public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
	{
		Note(options);
		return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
	}

	public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
		IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		Note(options);
		await Task.Yield();
		yield return new ChatResponseUpdate(ChatRole.Assistant, answer);
	}

	public object? GetService(Type serviceType, object? serviceKey = null) => null;

	public void Dispose()
	{
	}

	void Note(ChatOptions? options)
	{
		lock (_gate)
		{
			_instructions.Add(options?.Instructions);
			_tools.Add([.. (options?.Tools ?? []).Select(t => t.Name)]);
		}
	}
}
