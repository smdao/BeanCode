using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The cloud models kept by the SDK: saved providers, the model in use, the check before choosing and the switch during a query.</summary>
public sealed class ModelHubTests : IDisposable
{
	const string Reply = """{"id":"x","object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"OK"},"finish_reason":"stop"}]}""";

	readonly string _data = Path.Combine(Path.GetTempPath(), "crewdaemon-models-" + Guid.NewGuid().ToString("N"));

	public void Dispose()
	{
		try { Directory.Delete(_data, true); } catch (IOException) { }
	}

	static CloudProvider Provider(string id, bool keyRequired = false, params string[] models) =>
		new(id, id.ToUpperInvariant(), $"https://{id}.example.com/v1", keyRequired, [.. models.Select(m => new CloudModel(m))]);

	static FakeHandler Answer(HttpStatusCode status, string body) =>
		new(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

	ModelHub Hub(FakeHandler? http = null, Func<ModelTarget, IChatClient>? create = null, Func<string, string?>? key = null) =>
		new(key ?? (_ => "k"), _data, http is null ? null : new HttpClient(http), null, create, (_, _) => Task.CompletedTask, noLastResort: true);

	[Fact]
	public async Task Providers_and_the_model_in_use_are_kept_in_the_data_folder()
	{
		var hub = Hub();
		await hub.SendAsync(new SaveProviders([Provider("groq", models: ["llama", "gemma"]), Provider("ovh", models: ["mistral"])]));
		var chosen = await hub.SendAsync(new ChooseModel("groq", "gemma", Check: false));
		Assert.True(chosen.Chosen);

		var again = Hub();
		Assert.Equal(["groq", "ovh"], again.Providers.Select(p => p.Id));
		Assert.Equal(new CloudModelRef("groq", "GROQ", "gemma"), again.Active);
		Assert.Equal("https://groq.example.com/v1", again.ActiveProvider!.Endpoint);
		Assert.True(File.Exists(Path.Combine(_data, "cloud-models.json")));
	}

	[Fact]
	public async Task A_model_is_chosen_only_after_it_answered_the_check()
	{
		var http = Answer(HttpStatusCode.TooManyRequests, """{"error":{"message":"Free usage limit reached"}}""");
		var hub = Hub(http);
		await hub.SendAsync(new SaveProviders([Provider("opencode", models: ["a", "b"])]));
		await hub.SendAsync(new ChooseModel("opencode", "a", Check: false));
		var events = new List<IModelEvent>();
		hub.Published += events.Add;

		var refused = await hub.SendAsync(new ChooseModel("opencode", "b"));
		Assert.False(refused.Chosen);
		Assert.Equal(QuotaFailureKind.QuotaExhausted, refused.Kind);
		Assert.Contains("HTTP 429", refused.Message);
		Assert.Equal("a", hub.Active!.Model);
		Assert.Equal(QuotaLevel.Exhausted, hub.Describe("opencode", "b").Level);
		Assert.DoesNotContain(events, e => e is ModelChosen);

		var ok = Hub(Answer(HttpStatusCode.OK, Reply));
		var result = await ok.SendAsync(new ChooseModel("opencode", "b"));
		Assert.True(result.Chosen);
		Assert.StartsWith("Answered in", result.Message);
		Assert.Equal("b", ok.Active!.Model);
	}

	[Fact]
	public async Task A_provider_that_needs_a_key_is_not_asked_without_one()
	{
		var http = Answer(HttpStatusCode.OK, Reply);
		var hub = Hub(http, key: _ => null);
		await hub.SendAsync(new SaveProviders([Provider("groq", keyRequired: true, "llama")]));
		var result = await hub.SendAsync(new ChooseModel("groq", "llama"));
		Assert.False(result.Chosen);
		Assert.Equal(QuotaFailureKind.NoKey, result.Kind);
		Assert.Empty(http.Requests);
		Assert.Null(hub.Active);
	}

	[Fact]
	public async Task An_unknown_provider_is_a_problem_and_removing_the_provider_in_use_lets_its_model_go()
	{
		var hub = Hub();
		Assert.NotNull((await hub.SendAsync(new ChooseModel("nope", "m"))).Problem);
		await hub.SendAsync(new SaveProviders([Provider("groq", models: "llama"), Provider("ovh", models: "mistral")]));
		await hub.SendAsync(new ChooseModel("groq", "llama", Check: false));
		Assert.False((await hub.SendAsync(new SaveProviders([Provider("groq", models: "llama")]))).ChoiceDropped);
		var saved = await hub.SendAsync(new SaveProviders([Provider("ovh", models: "mistral")]));
		Assert.True(saved.ChoiceDropped);
		Assert.Null(hub.Active);
	}

	[Fact]
	public async Task A_query_moves_to_a_stand_in_tells_the_stream_and_keeps_it_for_the_next_query()
	{
		var chats = new Dictionary<string, ScriptedChat>
		{
			["groq/a"] = new("a", fail: true),
			["groq/b"] = new("b"),
			["ovh/c"] = new("c"),
		};
		var hub = Hub(create: t => chats[t.Key]);
		await hub.SendAsync(new SaveProviders([Provider("groq", models: ["a", "b"]), Provider("ovh", models: "c")]));
		await hub.SendAsync(new ChooseModel("groq", "a", Check: false));
		await using var client = new AgentClient(new AgentClientOptions { UseCloudModels = true, Models = hub, DataPath = _data, Tools = [] });

		var messages = new List<AgentMessage>();
		await foreach (var m in client.QueryAsync("Hello"))
			messages.Add(m);

		var switched = Assert.Single(messages.OfType<ModelSwitchedMessage>());
		Assert.Equal("a", switched.From.Model);
		Assert.Equal(new CloudModelRef("groq", "GROQ", "b"), switched.To);
		Assert.Equal(QuotaFailureKind.QuotaExhausted, switched.Kind);
		Assert.Equal("b", messages.OfType<ResultMessage>().Single().Result);
		Assert.Equal("b", hub.Active!.Model);
		Assert.Contains("try again", hub.Describe("groq", "a").Text);

		// The next query goes to b at once; a is not asked again before its quota resets.
		await foreach (var _ in client.QueryAsync("Again")) { }
		Assert.Equal(1, chats["groq/a"].Calls);
		Assert.Equal(2, chats["groq/b"].Calls);
		Assert.Equal(0, chats["ovh/c"].Calls);
	}

	[Fact]
	public async Task Without_a_chosen_model_the_query_says_so()
	{
		var hub = Hub(create: _ => new ScriptedChat("x"));
		await using var client = new AgentClient(new AgentClientOptions { UseCloudModels = true, Models = hub, DataPath = _data, Tools = [] });
		ResultMessage? result = null;
		await foreach (var m in client.QueryAsync("Hello"))
			result = m as ResultMessage ?? result;
		Assert.True(result!.IsError);
		Assert.Contains("No cloud model is chosen", result.Result + string.Join(" ", result.Errors ?? []));
	}

	/// <summary>Answers with its name, or refuses with "free quota used up".</summary>
	sealed class ScriptedChat(string name, bool fail = false) : IChatClient
	{
		public int Calls;

		static Exception Refusal() => new HttpRequestException("insufficient_quota: free tier exhausted", null, HttpStatusCode.TooManyRequests);

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
		{
			Calls++;
			return fail ? throw Refusal() : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, name)));
		}

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			Calls++;
			await Task.Yield();
			if (fail)
				throw Refusal();
			yield return new ChatResponseUpdate(ChatRole.Assistant, name);
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}
}
