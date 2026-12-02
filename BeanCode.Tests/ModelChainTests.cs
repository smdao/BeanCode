using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The agent loop's model chain (BeanCode.Harness.Core): the models are tried in order and the first that answers is used.</summary>
public class ModelChainTests
{
	sealed class Model(string text, Exception? failBefore = null, Exception? failAfter = null) : IContentGenerator
	{
		public int Calls;

		public Task<GenerateContentResponse> GenerateContentAsync(GenerateContentParameters request, string userPromptId, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<IAsyncEnumerable<GenerateContentResponse>> GenerateContentStreamAsync(GenerateContentParameters request, string userPromptId, CancellationToken cancellationToken)
		{
			Calls++;
			return Task.FromResult(Stream());
		}

		async IAsyncEnumerable<GenerateContentResponse> Stream([EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			await Task.Yield();
			if (failBefore is not null)
				throw failBefore;
			yield return new GenerateContentResponse { Candidates = [new Candidate { Content = Content.Model(Part.FromText(text)), FinishReason = FinishReason.STOP }] };
			if (failAfter is not null)
				throw failAfter;
		}
	}

	static readonly GenerateContentParameters Request = new() { Model = "m", Contents = [Content.User(Part.FromText("hi"))] };

	static async Task<string> ReadAsync(IContentGenerator generator)
	{
		var text = "";
		await foreach (var chunk in await generator.GenerateContentStreamAsync(Request, "p", CancellationToken.None))
			text += string.Concat(chunk.Candidates![0].Content!.Parts!.Select(p => p.Text));
		return text;
	}

	[Fact]
	public async Task A_model_that_fails_before_answering_hands_the_request_to_the_next_one()
	{
		var cloud = new Model("cloud", failBefore: new InvalidOperationException("No free quota left."));
		var device = new Model("device");
		var chain = new FallbackContentGenerator([new("cloud", cloud), new("apple-intelligence", device)]);
		var switches = new List<string>();
		chain.Switched += (from, to, error) => switches.Add($"{from.Id}>{to.Id}:{error.Message}");

		Assert.Equal("device", await ReadAsync(chain));
		Assert.Equal(["cloud>apple-intelligence:No free quota left."], switches);
		// The rest of the run stays on the model that answered.
		Assert.Equal("device", await ReadAsync(chain));
		Assert.Equal(1, cloud.Calls);
		Assert.Equal("apple-intelligence", chain.Current.Id);
	}

	[Fact]
	public async Task The_first_model_that_answers_is_used()
	{
		var cloud = new Model("cloud");
		var device = new Model("device");
		var chain = new FallbackContentGenerator([new("cloud", cloud), new("apple-intelligence", device)]);

		Assert.Equal("cloud", await ReadAsync(chain));
		Assert.Equal(0, device.Calls);
	}

	[Fact]
	public async Task A_failure_after_the_answer_started_is_not_handed_on()
	{
		var chain = new FallbackContentGenerator([new("cloud", new Model("par", failAfter: new InvalidOperationException("broken"))), new("device", new Model("device"))]);

		await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(chain));
		Assert.Equal("cloud", chain.Current.Id);
	}

	[Fact]
	public async Task A_full_window_and_the_last_model_fail_as_they_are()
	{
		var overflow = new FallbackContentGenerator([new("a", new Model("a", failBefore: new InvalidOperationException("exceededContextWindowSize"))), new("b", new Model("b"))]);
		await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(overflow));

		var last = new FallbackContentGenerator([new("a", new Model("a", failBefore: new InvalidOperationException("down"))), new("b", new Model("b", failBefore: new InvalidOperationException("also down")))]);
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(last));
		Assert.Equal("also down", error.Message);
	}
}
