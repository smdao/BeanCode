using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// The agent loop's model transport (<see cref="IContentGenerator"/>) over a Microsoft.Extensions.AI <see cref="IChatClient"/>.
/// A model that runs tools inside its own call (Apple Intelligence) returns the calls it already ran together with their results;
/// those are never handed to the loop, so a tool never runs twice.
/// </summary>
/// <param name="client">The model.</param>
/// <param name="resolveTool">Finds the function of a declared tool, so a model that runs tools itself can call it; null sends declarations only.</param>
public class ChatClientContentGenerator(IChatClient client, Func<string, AIFunction?>? resolveTool = null) : IContentGenerator
{
	/// <summary>The model this generator calls.</summary>
	public IChatClient Client => client;

	/// <summary>Changes the options of every call (reasoning effort, provider settings) before it is sent.</summary>
	public Action<ChatOptions>? ConfigureOptions { get; set; }

	/// <summary>How many tokens of the pictures that tools returned stay as pictures in what a call is sent; older ones become a line of text (see <see cref="ToolImageBudget"/>).</summary>
	public int ToolImageTokenBudget { get; set; } = ToolImageBudget.DefaultTokens;

	public async Task<GenerateContentResponse> GenerateContentAsync(GenerateContentParameters request, string userPromptId, CancellationToken cancellationToken)
	{
		var updates = new List<GenerateContentResponse>();
		await foreach (var chunk in StreamAsync(request, cancellationToken).ConfigureAwait(false))
			updates.Add(chunk);
		var parts = updates.SelectMany(u => u.Candidates?.FirstOrDefault()?.Content?.Parts ?? []).ToList();
		var last = updates.LastOrDefault();
		return new GenerateContentResponse
		{
			Candidates = [new Candidate { Content = Content.Model([.. parts]), FinishReason = last?.Candidates?.FirstOrDefault()?.FinishReason ?? FinishReason.STOP }],
			UsageMetadata = last?.UsageMetadata,
		};
	}

	public Task<IAsyncEnumerable<GenerateContentResponse>> GenerateContentStreamAsync(GenerateContentParameters request, string userPromptId, CancellationToken cancellationToken) =>
		Task.FromResult(StreamAsync(request, cancellationToken));

	/// <summary>Turns a failure of the model into the exception the loop reports; the default keeps it as it is.</summary>
	protected virtual Exception MapError(Exception error) => error;

	async IAsyncEnumerable<GenerateContentResponse> StreamAsync(GenerateContentParameters request, [EnumeratorCancellation] CancellationToken cancellationToken)
	{
		var messages = ChatMessageMapper.ToChatMessages(request.Contents);
		ToolImageBudget.Apply(messages, ToolImageTokenBudget);
		var options = ChatMessageMapper.ToChatOptions(request.Config, resolveTool);
		ConfigureOptions?.Invoke(options);

		var calls = new List<FunctionCallContent>();
		var answered = new HashSet<string>(StringComparer.Ordinal);
		string? finish = null;
		UsageMetadata? usage = null;
		await using var stream = client.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
		while (true)
		{
			ChatResponseUpdate update;
			try
			{
				if (!await stream.MoveNextAsync().ConfigureAwait(false))
					break;
				update = stream.Current;
			}
			catch (Exception error) when (error is not OperationCanceledException && MapError(error) is var mapped && !ReferenceEquals(mapped, error))
			{
				throw mapped;
			}

			var parts = new List<Part>();
			foreach (var item in update.Contents)
			{
				switch (item)
				{
					case TextReasoningContent thought when thought.Text.Length > 0:
						parts.Add(new Part { Text = thought.Text, Thought = true });
						break;
					case TextContent text when text.Text.Length > 0:
						parts.Add(Part.FromText(text.Text));
						break;
					case FunctionResultContent result:
						answered.Add(result.CallId);
						break;
					case FunctionCallContent call when !call.InformationalOnly:
						calls.Add(call);
						break;
					case UsageContent counts:
						usage = Usage(counts.Details);
						break;
				}
			}
			if (update.FinishReason is { } reason)
				finish = Finish(reason);
			if (parts.Count > 0)
				yield return Chunk(parts, null, null);
		}

		// Calls the model already ran (their results came back in the same stream) are done; the rest go to the loop's tool scheduler.
		var pending = calls.Where(c => !answered.Contains(c.CallId)).ToList();
		var callParts = ChatMessageMapper.ToContents([new ChatMessage(ChatRole.Assistant, [.. pending])]).SelectMany(c => c.Parts ?? []).ToList();
		yield return Chunk(callParts, finish ?? FinishReason.STOP, usage);
	}

	static GenerateContentResponse Chunk(List<Part> parts, string? finish, UsageMetadata? usage) => new()
	{
		Candidates = [new Candidate { Content = Content.Model([.. parts]), FinishReason = finish }],
		UsageMetadata = usage,
	};

	static UsageMetadata Usage(UsageDetails details) => new()
	{
		PromptTokenCount = (int?)details.InputTokenCount,
		CandidatesTokenCount = (int?)details.OutputTokenCount,
		TotalTokenCount = (int?)details.TotalTokenCount,
	};

	static string Finish(ChatFinishReason reason) =>
		reason == ChatFinishReason.Length ? FinishReason.MAX_TOKENS
		: reason == ChatFinishReason.ContentFilter ? FinishReason.SAFETY
		: FinishReason.STOP;
}
