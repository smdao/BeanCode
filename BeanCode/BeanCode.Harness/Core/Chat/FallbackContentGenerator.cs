using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Core.Chat;

/// <summary>One model the agent loop may use: its id and its transport.</summary>
public sealed record ModelCandidate(string Id, IContentGenerator Generator);

/// <summary>
/// The agent loop's model chain: the models are tried in order and the first that answers is used. A model that fails before its answer
/// starts (no quota left, no network, not available on this device) hands the request to the next one; once a model has started to
/// answer, its failure is the request's failure. After a switch the rest of the run stays on the model that answered.
/// </summary>
public sealed class FallbackContentGenerator(IReadOnlyList<ModelCandidate> candidates) : IContentGenerator
{
	int _current;

	/// <summary>The loop moved from one model to the next: the ids of both and the failure of the first.</summary>
	public event Action<ModelCandidate, ModelCandidate, Exception>? Switched;

	/// <summary>The model in use now.</summary>
	public ModelCandidate Current => candidates[Volatile.Read(ref _current)];

	public async Task<GenerateContentResponse> GenerateContentAsync(GenerateContentParameters request, string userPromptId, CancellationToken cancellationToken)
	{
		for (var i = Volatile.Read(ref _current); ; i++)
		{
			try
			{
				return await candidates[i].Generator.GenerateContentAsync(request, userPromptId, cancellationToken).ConfigureAwait(false);
			}
			catch (Exception error) when (CanMoveOn(i, error, cancellationToken))
			{
				MoveOn(i, error);
			}
		}
	}

	public Task<IAsyncEnumerable<GenerateContentResponse>> GenerateContentStreamAsync(GenerateContentParameters request, string userPromptId, CancellationToken cancellationToken) =>
		Task.FromResult(StreamAsync(request, userPromptId, cancellationToken));

	async IAsyncEnumerable<GenerateContentResponse> StreamAsync(GenerateContentParameters request, string userPromptId, [EnumeratorCancellation] CancellationToken cancellationToken)
	{
		for (var i = Volatile.Read(ref _current); ; i++)
		{
			IAsyncEnumerator<GenerateContentResponse>? stream = null;
			bool any;
			try
			{
				stream = (await candidates[i].Generator.GenerateContentStreamAsync(request, userPromptId, cancellationToken).ConfigureAwait(false)).GetAsyncEnumerator(cancellationToken);
				any = await stream.MoveNextAsync().ConfigureAwait(false);
			}
			catch (Exception error) when (CanMoveOn(i, error, cancellationToken))
			{
				if (stream is not null)
					await stream.DisposeAsync().ConfigureAwait(false);
				MoveOn(i, error);
				continue;
			}

			// This model answers: its stream is the request's stream.
			try
			{
				if (!any)
					yield break;
				yield return stream.Current;
				while (await stream.MoveNextAsync().ConfigureAwait(false))
					yield return stream.Current;
			}
			finally
			{
				await stream.DisposeAsync().ConfigureAwait(false);
			}
			yield break;
		}
	}

	// The next model is asked unless this was the last one, the run was cancelled, or the window was full (the loop shrinks the history and asks the same model again).
	bool CanMoveOn(int index, Exception error, CancellationToken cancellationToken) =>
		index + 1 < candidates.Count
		&& !cancellationToken.IsCancellationRequested
		&& error is not OperationCanceledException
		&& !IsContextOverflow(error);

	void MoveOn(int index, Exception error)
	{
		Volatile.Write(ref _current, index + 1);
		Switched?.Invoke(candidates[index], candidates[index + 1], error);
	}

	static bool IsContextOverflow(Exception error)
	{
		var message = error.GetBaseException().Message;
		return message.Contains("exceededContextWindowSize", StringComparison.OrdinalIgnoreCase) || message.Contains("context window", StringComparison.OrdinalIgnoreCase)
			|| message.Contains("context length", StringComparison.OrdinalIgnoreCase);
	}
}
