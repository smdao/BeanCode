using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.EssentialsAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// Apple Intelligence runs the tools itself and starts every call of one response at once (measured on the CLI: three TaskCreate calls began
/// before any finished, and the task ids came out in another order each run). The on-device generator makes them run one at a time.
/// </summary>
public class OnDeviceToolOrderTests
{
	/// <summary>A model that, like Apple Intelligence, calls every tool it was given at the same time inside its own call.</summary>
	sealed class ParallelCaller : IChatClient
	{
		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var functions = options?.Tools?.OfType<AIFunction>().ToList() ?? [];
			await Task.WhenAll(functions.Select(f => Task.Run(async () => await f.InvokeAsync(new AIFunctionArguments(), cancellationToken), cancellationToken)));
			yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
		}

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public object? GetService(Type serviceType, object? serviceKey = null) => null;
		public void Dispose() { }
	}

	[Fact]
	public async Task Tool_calls_the_on_device_model_starts_together_run_one_at_a_time()
	{
		var running = 0;
		var most = 0;
		var finished = new List<string>();
		AIFunction Tool(string name) => AIFunctionFactory.Create(async () =>
		{
			var now = Interlocked.Increment(ref running);
			lock (finished)
				most = Math.Max(most, now);
			await Task.Delay(50);
			lock (finished)
				finished.Add(name);
			Interlocked.Decrement(ref running);
			return name;
		}, name);
		var tools = new[] { "a", "b", "c" }.ToDictionary(n => n, Tool);
		var generator = new OnDeviceContentGenerator(new ParallelCaller(), n => tools.GetValueOrDefault(n));

		var answer = await generator.GenerateContentAsync(new GenerateContentParameters
		{
			Model = "apple-intelligence",
			Contents = [Content.User(Part.FromText("go"))],
			Config = new GenerateContentConfig { Tools = [new Tool { FunctionDeclarations = [.. tools.Keys.Select(n => new FunctionDeclaration { Name = n })] }] },
		}, "p", CancellationToken.None);

		Assert.Equal(1, most);
		Assert.Equal(3, finished.Count);
		Assert.Equal("done", answer.Candidates![0].Content!.Parts![0].Text);
	}

	[Fact]
	public async Task Two_generators_do_not_wait_for_each_other()
	{
		var gate = new TaskCompletionSource();
		var blocking = AIFunctionFactory.Create(async () => { await gate.Task; return "x"; }, "block");
		var quick = AIFunctionFactory.Create(() => "y", "quick");
		var first = new OnDeviceContentGenerator(new ParallelCaller(), _ => blocking);
		var second = new OnDeviceContentGenerator(new ParallelCaller(), _ => quick);
		GenerateContentParameters Request(string name) => new()
		{
			Model = "apple-intelligence",
			Contents = [Content.User(Part.FromText("go"))],
			Config = new GenerateContentConfig { Tools = [new Tool { FunctionDeclarations = [new FunctionDeclaration { Name = name }] }] },
		};

		var slow = first.GenerateContentAsync(Request("block"), "p", CancellationToken.None);
		await second.GenerateContentAsync(Request("quick"), "p", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
		gate.SetResult();
		await slow.WaitAsync(TimeSpan.FromSeconds(10));
	}
}
