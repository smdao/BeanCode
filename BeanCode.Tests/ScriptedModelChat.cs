using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace BeanCode.Tests;

/// <summary>
/// A model that answers each call with the next scripted reply (the last one repeats) and writes down the messages it was sent.
/// A reply gets the call's options, so it can run the tools it was given itself, the way Apple Intelligence does.
/// </summary>
internal sealed class ScriptedModelChat(params Func<ChatOptions?, IList<AIContent>>[] replies) : IChatClient
{
	int _next;

	/// <summary>The messages of each model call, in order.</summary>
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
