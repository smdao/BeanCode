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
using System.Text;

namespace BeanCode.Tests;

/// <summary>The check that a model can chat before it is chosen.</summary>
public class ModelProbeServiceTests
{
	const string Endpoint = "https://api.example.com/v1";
	const string Reply = """{"id":"x","object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"OK"},"finish_reason":"stop"}]}""";

	static (ModelProbeService Probe, ModelQuotaTracker Tracker) Make(FakeHandler handler)
	{
		var tracker = new ModelQuotaTracker();
		return (new ModelProbeService(tracker, new HttpClient(handler)), tracker);
	}

	static FakeHandler Answer(HttpStatusCode status, string body, params (string, string)[] headers) => new(_ =>
	{
		var r = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
		foreach (var (k, v) in headers)
			r.Headers.TryAddWithoutValidation(k, v);
		return r;
	});

	[Fact]
	public async Task A_model_that_answers_can_be_chosen_and_its_quota_is_read()
	{
		var handler = Answer(HttpStatusCode.OK, Reply, ("x-ratelimit-remaining-requests", "999"), ("x-ratelimit-limit-requests", "1000"));
		var (probe, tracker) = Make(handler);
		var result = await probe.ProbeAsync("groq", Endpoint, "llama", "sk-1", keyRequired: true);
		Assert.True(result.Ok);
		Assert.Equal(999, result.Quota!.RemainingRequests);
		Assert.NotNull(tracker.Get("groq", "llama")!.LastOk);
		var request = Assert.Single(handler.Requests);
		Assert.Equal("https://api.example.com/v1/chat/completions", request.RequestUri!.ToString());
		Assert.Equal("sk-1", request.Headers.Authorization!.Parameter);
		Assert.Contains("\"max_tokens\":8", handler.Bodies[0]);
		Assert.Contains("\"model\":\"llama\"", handler.Bodies[0]);
	}

	[Fact]
	public async Task A_provider_that_needs_a_key_is_not_asked_without_one()
	{
		var handler = Answer(HttpStatusCode.OK, Reply);
		var (probe, _) = Make(handler);
		var result = await probe.ProbeAsync("groq", Endpoint, "llama", "  ", keyRequired: true);
		Assert.False(result.Ok);
		Assert.Equal(QuotaFailureKind.NoKey, result.Kind);
		Assert.Empty(handler.Requests);
	}

	[Fact]
	public async Task A_keyless_provider_is_asked_without_an_Authorization_header()
	{
		var handler = Answer(HttpStatusCode.OK, Reply);
		var (probe, _) = Make(handler);
		Assert.True((await probe.ProbeAsync("kilo", Endpoint, "m", null, keyRequired: false)).Ok);
		Assert.Null(handler.Requests[0].Headers.Authorization);
	}

	[Theory]
	[InlineData(429, """{"error":{"message":"Rate limit exceeded: free-models-per-day"}}""", QuotaFailureKind.QuotaExhausted)]
	[InlineData(429, """{"error":{"message":"Too many requests"}}""", QuotaFailureKind.RateLimited)]
	[InlineData(402, """{"error":{"message":"Insufficient credits"}}""", QuotaFailureKind.PaymentRequired)]
	[InlineData(401, """{"error":{"message":"Invalid API key"}}""", QuotaFailureKind.Unauthorized)]
	[InlineData(404, """{"error":{"message":"The model does not exist"}}""", QuotaFailureKind.ModelNotFound)]
	public async Task A_refusal_says_why_and_blocks_the_model(int status, string body, QuotaFailureKind kind)
	{
		var (probe, tracker) = Make(Answer((HttpStatusCode)status, body));
		var result = await probe.ProbeAsync("p", Endpoint, "m", "k", keyRequired: true);
		Assert.False(result.Ok);
		Assert.Equal(kind, result.Kind);
		Assert.Contains($"HTTP {status}", result.Message);
		Assert.NotNull(result.RetryAt);
		Assert.True(tracker.IsBlocked("p", "m", out _));
	}

	[Fact]
	public async Task A_header_sent_twice_does_not_break_the_probe()
	{
		var (probe, _) = Make(Answer((HttpStatusCode)429, """{"error":{"message":"Too many requests"}}""", ("Server-Timing", "a;dur=1"), ("Server-Timing", "b;dur=2"), ("Retry-After", "30")));
		var result = await probe.ProbeAsync("p", Endpoint, "m", "k", keyRequired: true);
		Assert.Equal(QuotaFailureKind.RateLimited, result.Kind);
		Assert.InRange((result.RetryAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 28, 30.5);
	}

	[Fact]
	public async Task A_model_that_refuses_max_tokens_is_asked_again_without_it()
	{
		var calls = 0;
		var handler = new FakeHandler(_ => ++calls == 1
			? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"message":"Unsupported parameter: 'max_tokens'. Use 'max_completion_tokens'."}}""") }
			: new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply) });
		var (probe, _) = Make(handler);
		Assert.True((await probe.ProbeAsync("o", Endpoint, "m", "k", keyRequired: true)).Ok);
		Assert.Equal(2, handler.Requests.Count);
		Assert.DoesNotContain("max_tokens", handler.Bodies[1]);
	}

	[Fact]
	public async Task A_success_clears_an_earlier_block()
	{
		var (probe, tracker) = Make(Answer(HttpStatusCode.OK, Reply));
		tracker.RecordFailure("p", "m", new QuotaFailure(QuotaFailureKind.QuotaExhausted, 429, "gone", DateTimeOffset.UtcNow.AddHours(1)));
		Assert.True((await probe.ProbeAsync("p", Endpoint, "m", "k", keyRequired: true)).Ok);
		Assert.False(tracker.IsBlocked("p", "m", out _));
	}

	[Fact]
	public async Task An_answer_that_is_not_a_chat_reply_fails()
	{
		var (probe, _) = Make(Answer(HttpStatusCode.OK, "<html>login</html>"));
		var result = await probe.ProbeAsync("p", Endpoint, "m", "k", keyRequired: true);
		Assert.False(result.Ok);
		Assert.Equal(QuotaFailureKind.Other, result.Kind);
	}

	[Fact]
	public async Task No_connection_and_no_answer_are_told()
	{
		var (probe, _) = Make(FakeHandler.Throw(new HttpRequestException("no route")));
		Assert.Equal(QuotaFailureKind.Network, (await probe.ProbeAsync("p", Endpoint, "m", "k", true)).Kind);

		var slow = new ModelProbeService(new ModelQuotaTracker(), new HttpClient(new FakeHandler(_ => { Thread.Sleep(300); throw new TaskCanceledException(); })), TimeSpan.FromMilliseconds(50));
		Assert.Equal(QuotaFailureKind.Timeout, (await slow.ProbeAsync("p", Endpoint, "m", "k", true)).Kind);
	}

	[Fact]
	public async Task OpenRouter_credits_are_fetched_with_the_key()
	{
		var handler = Answer(HttpStatusCode.OK, """{"data":{"limit":null,"usage":0,"is_free_tier":true}}""");
		var (probe, tracker) = Make(handler);
		var snapshot = await probe.FetchCreditsAsync("openrouter", "https://openrouter.ai/api/v1", "sk-or");
		Assert.True(snapshot!.FreeTier);
		Assert.Equal("https://openrouter.ai/api/v1/key", handler.Requests[0].RequestUri!.ToString());
		Assert.True(tracker.GetProvider("openrouter")!.FreeTier);
		// Other providers have no credits address; no key means no request.
		Assert.Null(await probe.FetchCreditsAsync("groq", "https://api.groq.com/openai/v1", "k"));
		Assert.Null(await probe.FetchCreditsAsync("openrouter", "https://openrouter.ai/api/v1", ""));
		Assert.Single(handler.Requests);
	}
}
