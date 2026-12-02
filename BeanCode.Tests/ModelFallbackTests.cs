using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Xunit;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace BeanCode.Tests;

/// <summary>Choosing a stand-in of the same kind and moving a turn to it when the model in use runs out of free quota.</summary>
public class ModelFallbackTests
{
	DateTimeOffset _now = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

	static CloudModel Row(string id, ModelSkills caps = ModelSkills.Text, int context = 128_000, string family = "", bool chat = true) =>
		new(id) { Skills = caps, Context = context, Family = family.Length > 0 ? family : null, IsChat = chat };

	static ModelTarget T(string provider, string model, CloudModel? row = null, bool keyMissing = false) =>
		new(provider, provider.ToUpperInvariant(), $"https://{provider}.example.com/v1", model, row ?? Row(model), keyMissing);

	static Exception Http(HttpStatusCode code, string message = "") => new HttpRequestException(message, null, code);

	ModelQuotaTracker Tracker() => new(null, () => _now);

	// ---- the planner ----

	[Fact]
	public void Models_of_the_same_provider_come_before_other_providers()
	{
		var current = T("groq", "llama-70b", Row("llama-70b", family: "llama"));
		var pool = new[]
		{
			T("cerebras", "llama-70b", Row("llama-70b", family: "llama")),   // same family elsewhere
			T("groq", "mistral-32b", Row("mistral-32b", family: "mistral")),
			T("groq", "llama-8b", Row("llama-8b", family: "llama")),
			T("openrouter", "gemma", Row("gemma")),
		};
		var ranked = FallbackPlanner.Rank(current, pool, Tracker(), QuotaFailureKind.QuotaExhausted);
		Assert.Equal(["groq/llama-8b", "groq/mistral-32b", "cerebras/llama-70b", "openrouter/gemma"], ranked.Select(r => r.Key));
	}

	[Fact]
	public void Only_models_of_the_same_kind_that_can_chat_now_are_kept()
	{
		var tracker = Tracker();
		var current = T("p", "vision-big", Row("vision-big", ModelSkills.Text | ModelSkills.Vision, 128_000));
		tracker.RecordFailure("p", "blocked", new QuotaFailure(QuotaFailureKind.QuotaExhausted, 429, "gone", _now.AddHours(1)));
		tracker.RecordFailure("p", "no-tools", new QuotaFailure(QuotaFailureKind.ToolsUnsupported, 400, "no tools"));
		var pool = new[]
		{
			T("p", "text-only", Row("text-only", ModelSkills.Text)),
			T("p", "small-window", Row("small-window", ModelSkills.Text | ModelSkills.Vision, 16_000)),
			T("p", "embedder", Row("embedder", ModelSkills.None, chat: false)),
			T("p", "blocked", Row("blocked", ModelSkills.Text | ModelSkills.Vision)),
			T("p", "no-tools", Row("no-tools", ModelSkills.Text | ModelSkills.Vision)),
			T("q", "no-key", Row("no-key", ModelSkills.Text | ModelSkills.Vision), keyMissing: true),
			T("q", "good", Row("good", ModelSkills.Text | ModelSkills.Vision, 64_000)),
			ModelTarget.AppleIntelligence,
		};
		Assert.Equal(["q/good"], FallbackPlanner.Rank(current, pool, tracker, QuotaFailureKind.RateLimited).Select(r => r.Key));
	}

	[Fact]
	public void A_model_that_answered_lately_is_preferred_and_tried_ones_are_left_out()
	{
		var tracker = Tracker();
		tracker.RecordProbeOk("p", "b");
		var current = T("p", "x");
		var pool = new[] { T("p", "a"), T("p", "b"), T("p", "c") };
		Assert.Equal("p/b", FallbackPlanner.Rank(current, pool, tracker, QuotaFailureKind.RateLimited)[0].Key);
		var tried = new HashSet<string> { "p/b" };
		Assert.DoesNotContain(FallbackPlanner.Rank(current, pool, tracker, QuotaFailureKind.RateLimited, tried), t => t.Key == "p/b");
	}

	[Fact]
	public void At_most_three_of_the_same_provider_and_six_in_all()
	{
		var current = T("p", "x");
		var pool = Enumerable.Range(0, 10).Select(i => T("p", $"m{i}")).Concat(Enumerable.Range(0, 10).Select(i => T("q", $"n{i}")));
		var ranked = FallbackPlanner.Rank(current, pool, Tracker(), QuotaFailureKind.RateLimited);
		Assert.Equal(FallbackPlanner.MaxCandidates, ranked.Count);
		Assert.Equal(FallbackPlanner.MaxSameProvider, ranked.Count(r => r.ProviderId == "p"));
		Assert.All(ranked.Take(3), r => Assert.Equal("p", r.ProviderId));
	}

	// ---- the client ----

	sealed class FakeChat(string name, Func<int, Exception?> fail) : IChatClient
	{
		public int Calls;
		public List<ChatMessage> LastMessages = [];
		public ChatOptions? LastOptions;

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
		{
			Calls++;
			LastMessages = [.. messages];
			LastOptions = options;
			if (fail(Calls) is { } ex)
				throw ex;
			return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, name)) { Usage = new UsageDetails { TotalTokenCount = 10 } });
		}

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			Calls++;
			LastMessages = [.. messages];
			LastOptions = options;
			await Task.Yield();
			if (fail(Calls) is { } ex)
				throw ex;
			yield return new ChatResponseUpdate(ChatRole.Assistant, name);
			yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { TotalTokenCount = 7 })] };
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}

	sealed class Setup
	{
		public required FallbackChatClient Client;
		public required Dictionary<string, FakeChat> Chats;
		public required List<ModelSwitch> Switches;
		public required ModelQuotaTracker Tracker;
		public required FallbackTurn Turn;
		public List<TimeSpan> Waits = [];
	}

	Setup Make(ModelTarget primary, IReadOnlyList<ModelTarget> pool, Dictionary<string, Func<int, Exception?>> failures, bool apple = false, ModelQuotaTracker? tracker = null)
	{
		tracker ??= Tracker();
		var chats = new Dictionary<string, FakeChat>();
		var switches = new List<ModelSwitch>();
		var turn = new FallbackTurn();
		var waits = new List<TimeSpan>();
		var client = new FallbackChatClient(primary,
			t => chats[t.Key] = new FakeChat(t.Model, failures.GetValueOrDefault(t.Key, _ => null)),
			(chosen, reason, tried, _) => Task.FromResult(FallbackPlanner.Rank(chosen, pool, tracker, reason, tried)),
			tracker, turn, apple ? ModelTarget.AppleIntelligence : null,
			(wait, _) => { waits.Add(wait); _now += wait; return Task.CompletedTask; });
		client.Switched += switches.Add;
		return new Setup { Client = client, Chats = chats, Switches = switches, Tracker = tracker, Turn = turn, Waits = waits };
	}

	static async Task<string> StreamText(IChatClient client, string prompt = "hi")
	{
		var text = "";
		await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, prompt)], new ChatOptions()))
			text += u.Text;
		return text;
	}

	[Fact]
	public async Task A_model_out_of_quota_hands_the_turn_to_a_model_of_the_same_provider()
	{
		var primary = T("groq", "a");
		var s = Make(primary, [T("groq", "b"), T("other", "c")], new() { ["groq/a"] = _ => Http(HttpStatusCode.TooManyRequests, "Rate limit reached") });
		Assert.Equal("b", await StreamText(s.Client));
		var change = Assert.Single(s.Switches);
		Assert.Equal("groq/a", change.From.Key);
		Assert.Equal("groq/b", change.To.Key);
		Assert.Equal(QuotaFailureKind.RateLimited, change.Reason.Kind);
		Assert.True(s.Tracker.IsBlocked("groq", "a", out _));
		Assert.Equal(1, s.Tracker.Get("groq", "b")!.RequestsToday);
		Assert.Equal(7, s.Tracker.Get("groq", "b")!.TokensToday);
		// The rest of the turn (the agent's next model call) stays on the stand-in.
		Assert.Equal("b", (await s.Client.GetResponseAsync("again")).Text);
		Assert.Equal(1, s.Chats["groq/a"].Calls);
	}

	[Fact]
	public async Task When_the_provider_account_is_out_the_turn_goes_to_another_provider()
	{
		var exhausted = (Func<int, Exception?>)(_ => Http(HttpStatusCode.TooManyRequests, "free-models-per-day"));
		var s = Make(T("or", "a"), [T("or", "b"), T("or", "c"), T("groq", "d")], new() { ["or/a"] = exhausted, ["or/b"] = exhausted, ["or/c"] = exhausted });
		Assert.Equal("d", (await s.Client.GetResponseAsync("hi")).Text);
		// a, then b; after the second "free quota used up" of the account, c is skipped.
		Assert.Equal(["or/b", "groq/d"], s.Switches.Select(x => x.To.Key));
		Assert.False(s.Chats.ContainsKey("or/c"));
	}

	[Fact]
	public async Task Apple_Intelligence_is_the_last_resort_with_no_tools_and_a_short_conversation()
	{
		var fail = (Func<int, Exception?>)(_ => Http(HttpStatusCode.PaymentRequired, "Insufficient credits"));
		var s = Make(T("or", "a"), [T("groq", "b")], new() { ["or/a"] = fail, ["groq/b"] = fail }, apple: true);
		var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "tool")] };
		var history = new List<ChatMessage>
		{
			new(ChatRole.System, new string('s', 20_000)),
			new(ChatRole.User, new string('u', 5_000)),
			new(ChatRole.Assistant, "earlier answer"),
			new(ChatRole.Tool, "tool output"),
			new(ChatRole.User, "the question"),
		};
		var response = await s.Client.GetResponseAsync(history, options);
		Assert.Equal("Apple Intelligence", response.Text);
		Assert.Equal(["groq/b", ModelTarget.AppleIntelligence.Key], s.Switches.Select(x => x.To.Key));
		Assert.True(s.Switches[^1].To.IsOnDevice);

		var device = s.Chats[ModelTarget.AppleIntelligence.Key];
		Assert.Null(device.LastOptions!.Tools);
		Assert.Equal(ChatRole.System, device.LastMessages[0].Role);
		Assert.DoesNotContain(device.LastMessages, m => m.Role == ChatRole.Tool);
		Assert.Equal("the question", device.LastMessages[^1].Text);
		Assert.True(device.LastMessages.Skip(1).Sum(m => m.Text.Length) <= FallbackChatClient.OnDeviceBudget);
		// The on-device model is not counted against a cloud quota.
		Assert.Null(s.Tracker.Get(ModelTarget.AppleIntelligence.ProviderId, ModelTarget.AppleIntelligence.Model));
	}

	[Fact]
	public async Task When_nothing_can_answer_the_error_says_what_was_tried()
	{
		var fail = (Func<int, Exception?>)(_ => Http(HttpStatusCode.TooManyRequests, "quota exceeded"));
		var s = Make(T("or", "a"), [T("groq", "b")], new()
		{
			["or/a"] = fail,
			["groq/b"] = fail,
			[ModelTarget.AppleIntelligence.Key] = _ => new InvalidOperationException("appleIntelligenceNotEnabled"),
		}, apple: true);
		var ex = await Assert.ThrowsAsync<ModelQuotaException>(() => StreamText(s.Client));
		Assert.StartsWith("a · OR cannot answer: Free quota used up", ex.Message);
		Assert.Contains("b · GROQ", ex.Message);
		Assert.Contains("Apple Intelligence (on this device): could not answer either (appleIntelligenceNotEnabled)", ex.Message);
		Assert.EndsWith("or choose another model.", ex.Message);
		Assert.Equal(1, s.Chats["or/a"].Calls);
		Assert.Equal(1, s.Chats["groq/b"].Calls);
		Assert.Equal(1, s.Chats[ModelTarget.AppleIntelligence.Key].Calls);
	}

	[Fact]
	public async Task An_error_that_is_not_about_quota_goes_up_as_it_was()
	{
		var boom = new InvalidOperationException("The server closed the connection");
		var s = Make(T("p", "a"), [T("p", "b")], new() { ["p/a"] = _ => boom }, apple: true);
		var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => s.Client.GetResponseAsync("hi"));
		Assert.Same(boom, ex);
		Assert.Empty(s.Switches);
		Assert.False(s.Tracker.IsBlocked("p", "a", out _));
	}

	[Fact]
	public async Task A_key_refused_by_the_chosen_model_is_not_hidden_but_a_stand_in_with_a_bad_key_is_skipped()
	{
		var s = Make(T("p", "a"), [T("q", "b"), T("r", "c")], new()
		{
			["p/a"] = _ => Http(HttpStatusCode.TooManyRequests),
			["q/b"] = _ => Http(HttpStatusCode.Unauthorized, "bad key"),
		});
		Assert.Equal("c", (await s.Client.GetResponseAsync("hi")).Text);

		var direct = Make(T("p", "a"), [T("q", "b")], new() { ["p/a"] = _ => Http(HttpStatusCode.Unauthorized, "bad key") });
		await Assert.ThrowsAsync<HttpRequestException>(() => direct.Client.GetResponseAsync("hi"));
		Assert.Empty(direct.Switches);
	}

	[Fact]
	public async Task A_model_the_tracker_knows_ran_out_is_skipped_before_it_is_asked()
	{
		var tracker = Tracker();
		tracker.RecordFailure("p", "a", new QuotaFailure(QuotaFailureKind.QuotaExhausted, 429, "Free quota used up", _now.AddHours(5)));
		var s = Make(T("p", "a"), [T("p", "b")], new(), tracker: tracker);
		Assert.Equal("b", await StreamText(s.Client));
		Assert.False(s.Chats.ContainsKey("p/a"));
		Assert.Single(s.Switches);
	}

	[Fact]
	public async Task A_short_rate_limit_with_no_stand_in_is_waited_out_once_before_Apple_Intelligence()
	{
		// The real cloud client, so the Retry-After header of the 429 is read.
		var calls = 0;
		var handler = new FakeHandler(_ =>
		{
			if (++calls == 1)
			{
				var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new System.Net.Http.StringContent("""{"error":{"message":"Rate limit reached for requests per minute"}}""") };
				limited.Headers.Add("Retry-After", "5");
				return limited;
			}
			return new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new System.Net.Http.StringContent("""{"id":"x","object":"chat.completion","created":1,"model":"a","choices":[{"index":0,"message":{"role":"assistant","content":"after the wait"},"finish_reason":"stop"}]}"""),
			};
		});
		var tracker = new ModelQuotaTracker();
		var waits = new List<TimeSpan>();
		var switches = new List<ModelSwitch>();
		var client = new FallbackChatClient(T("p", "a"), t => t.IsOnDevice ? new FakeChat("device", _ => null) : CloudChatClient.Create(t.Endpoint, t.Model, "k", new HttpClient(handler)),
			(c, r, tried, _) => Task.FromResult<IReadOnlyList<ModelTarget>>([]), tracker, new FallbackTurn(), ModelTarget.AppleIntelligence,
			(wait, _) => { waits.Add(wait); return Task.CompletedTask; });
		client.Switched += switches.Add;
		Assert.Equal("after the wait", (await client.GetResponseAsync("hi")).Text);
		Assert.InRange(Assert.Single(waits), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));
		Assert.Empty(switches);
		Assert.Equal(2, calls);
	}

	[Fact]
	public async Task A_long_rate_limit_with_no_cloud_stand_in_goes_to_Apple_Intelligence()
	{
		var s = Make(T("p", "a"), [], new() { ["p/a"] = _ => Http(HttpStatusCode.TooManyRequests, "Rate limit reached") }, apple: true);
		Assert.Equal("Apple Intelligence", (await s.Client.GetResponseAsync("hi")).Text);
		Assert.Empty(s.Waits);
		Assert.True(Assert.Single(s.Switches).To.IsOnDevice);
	}

	[Fact]
	public async Task A_failure_after_part_of_the_answer_is_not_sent_again()
	{
		var chat = new PartlyFailingChat();
		var switches = new List<ModelSwitch>();
		var client = new FallbackChatClient(T("p", "a"), _ => chat,
			(c, r, tried, _) => Task.FromResult<IReadOnlyList<ModelTarget>>([T("p", "b")]), Tracker(), new FallbackTurn());
		client.Switched += switches.Add;
		await Assert.ThrowsAsync<HttpRequestException>(() => StreamText(client));
		Assert.Empty(switches);
	}

	sealed class PartlyFailingChat : IChatClient
	{
		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			await Task.Yield();
			yield return new ChatResponseUpdate(ChatRole.Assistant, "part");
			throw new HttpRequestException("cut", null, HttpStatusCode.TooManyRequests);
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}

	[Fact]
	public async Task Each_model_is_tried_at_most_once_per_turn()
	{
		var fail = (Func<int, Exception?>)(_ => Http(HttpStatusCode.TooManyRequests, "Rate limit reached"));
		var pool = Enumerable.Range(0, 12).Select(i => T(i % 2 == 0 ? "p" : "q", $"m{i}")).ToList();
		var failures = pool.ToDictionary(t => t.Key, _ => fail);
		failures["p/a"] = fail;
		var s = Make(T("p", "a"), pool, failures);
		await Assert.ThrowsAsync<ModelQuotaException>(() => s.Client.GetResponseAsync("hi"));
		Assert.All(s.Chats.Values, c => Assert.Equal(1, c.Calls));
		// The chosen model and at most MaxCandidates stand-ins.
		Assert.Equal(FallbackPlanner.MaxCandidates + 1, s.Chats.Count);
		Assert.Equal(s.Switches.Count, s.Switches.Select(x => x.To.Key).Distinct().Count());
	}
}
