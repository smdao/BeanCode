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
using Microsoft.Extensions.AI;

namespace BeanCode.Tests;

/// <summary>Reading the free quota: rate-limit headers, the catalog's limits, provider errors and OpenRouter credits.</summary>
public class ModelQuotaTests
{
	static readonly DateTimeOffset Now = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

	static KeyValuePair<string, string>[] H(params (string Key, string Value)[] pairs) => [.. pairs.Select(p => new KeyValuePair<string, string>(p.Key, p.Value))];

	// ---- headers ----

	[Fact]
	public void Groq_headers_give_requests_and_tokens_with_their_resets()
	{
		var s = RateLimitHeaders.Parse(H(
			("x-ratelimit-limit-requests", "14400"), ("x-ratelimit-remaining-requests", "14370"), ("x-ratelimit-reset-requests", "2m59.56s"),
			("x-ratelimit-limit-tokens", "6000"), ("x-ratelimit-remaining-tokens", "5997"), ("x-ratelimit-reset-tokens", "7.66s")), Now)!;
		Assert.Equal(14370, s.RemainingRequests);
		Assert.Equal(14400, s.LimitRequests);
		Assert.Equal(5997, s.RemainingTokens);
		Assert.Equal(6000, s.LimitTokens);
		Assert.Equal(Now.AddSeconds(179.56), s.RequestsResetAt!.Value, TimeSpan.FromMilliseconds(5));
		Assert.Equal(Now.AddSeconds(7.66), s.TokensResetAt!.Value, TimeSpan.FromMilliseconds(5));
		Assert.False(s.IsExhausted(Now));
	}

	[Fact]
	public void OpenRouter_headers_have_a_reset_in_unix_milliseconds()
	{
		var reset = Now.AddHours(3);
		var s = RateLimitHeaders.Parse(H(("X-RateLimit-Limit", "50"), ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", reset.ToUnixTimeMilliseconds().ToString())), Now)!;
		Assert.Equal(0, s.RemainingRequests);
		Assert.Equal(50, s.LimitRequests);
		Assert.Equal(reset, s.RequestsResetAt);
		Assert.True(s.IsExhausted(Now));
		Assert.False(s.IsExhausted(reset.AddSeconds(1)));
		Assert.Equal(reset, s.ResetAt);
	}

	[Fact]
	public void A_daily_request_limit_wins_over_a_per_minute_one()
	{
		var s = RateLimitHeaders.Parse(H(
			("x-ratelimit-limit-requests-day", "14400"), ("x-ratelimit-remaining-requests-day", "14000"),
			("x-ratelimit-remaining-requests", "29"), ("x-ratelimit-remaining-tokens-minute", "59000")), Now)!;
		Assert.Equal(14000, s.RemainingRequests);
		Assert.Equal(14400, s.LimitRequests);
		Assert.Equal(59000, s.RemainingTokens);
	}

	[Fact]
	public void Retry_after_alone_means_nothing_is_left_until_then()
	{
		var s = RateLimitHeaders.Parse(H(("Retry-After", "30")), Now)!;
		Assert.Equal(0, s.RemainingRequests);
		Assert.Equal(Now.AddSeconds(30), s.RequestsResetAt);
		Assert.True(s.IsExhausted(Now));
	}

	[Fact]
	public void Headers_without_limits_give_no_snapshot()
	{
		Assert.Null(RateLimitHeaders.Parse(H(("content-type", "application/json"), ("x-request-id", "abc")), Now));
	}

	[Theory]
	[InlineData("6m0s", 360)]
	[InlineData("1.5s", 1.5)]
	[InlineData("20ms", 0.02)]
	[InlineData("2h30m", 9000)]
	[InlineData("45", 45)]
	public void Reset_durations_are_read(string text, double seconds)
	{
		Assert.Equal(Now.AddSeconds(seconds), RateLimitHeaders.ParseReset(text, Now)!.Value, TimeSpan.FromMilliseconds(1));
	}

	[Fact]
	public void Reset_dates_and_unix_seconds_are_read()
	{
		Assert.Equal(Now.AddHours(1), RateLimitHeaders.ParseReset(Now.AddHours(1).ToUnixTimeSeconds().ToString(), Now));
		Assert.Equal(Now.AddHours(2), RateLimitHeaders.ParseReset("2026-11-17T12:00:00Z", Now));
		Assert.Null(RateLimitHeaders.ParseReset("soon", Now));
	}

	// ---- catalog limits ----

	[Fact]
	public void The_catalog_limits_of_Groq_are_read()
	{
		var limits = FreeLimits.Parse("30 RPM, 1,000 RPD, 8,000 TPM, 200,000 TPD");
		Assert.Equal(
			[new FreeLimit(false, QuotaWindow.Minute, 30), new FreeLimit(false, QuotaWindow.Day, 1000), new FreeLimit(true, QuotaWindow.Minute, 8000), new FreeLimit(true, QuotaWindow.Day, 200_000)],
			limits);
	}

	[Theory]
	[InlineData("200 req/day (free tier)", false, (int)QuotaWindow.Day, 200)]
	[InlineData("200 req/hr", false, (int)QuotaWindow.Hour, 200)]
	[InlineData("~1M tokens/month (shared, varies by model)", true, (int)QuotaWindow.Month, 1_000_000)]
	[InlineData("15 RPM, 20K TPD", false, (int)QuotaWindow.Minute, 15)]
	[InlineData("~1 RPS, 500K TPM", false, (int)QuotaWindow.Minute, 60)]
	public void Catalog_limit_texts_are_read(string text, bool tokens, int window, long amount)
	{
		Assert.Equal(new FreeLimit(tokens, (QuotaWindow)window, amount), FreeLimits.Parse(text)[0]);
	}

	[Theory]
	[InlineData("Varies by model and account")]
	[InlineData("Community-powered, no hard cap")]
	[InlineData("1 concurrent request")]
	[InlineData("")]
	[InlineData(null)]
	public void Texts_without_a_limit_give_none(string? text)
	{
		Assert.Empty(FreeLimits.Parse(text));
	}

	// ---- errors ----

	[Theory]
	[InlineData(429, "Rate limit reached for model in organization on requests per minute", QuotaFailureKind.RateLimited)]
	[InlineData(429, """{"error":{"message":"You exceeded your current quota","code":"insufficient_quota"}}""", QuotaFailureKind.QuotaExhausted)]
	[InlineData(429, "Rate limit exceeded: free-models-per-day", QuotaFailureKind.QuotaExhausted)]
	[InlineData(429, "Free usage limit reached. Free models work in OpenCode; subscribe to OpenCode Go to keep going", QuotaFailureKind.QuotaExhausted)]
	[InlineData(402, "Insufficient credits", QuotaFailureKind.PaymentRequired)]
	[InlineData(403, "Your free tier is exhausted", QuotaFailureKind.QuotaExhausted)]
	[InlineData(403, "Forbidden", QuotaFailureKind.Unauthorized)]
	[InlineData(401, "Invalid API key", QuotaFailureKind.Unauthorized)]
	[InlineData(404, "Not found", QuotaFailureKind.ModelNotFound)]
	[InlineData(400, "The model `foo` does not exist", QuotaFailureKind.ModelNotFound)]
	[InlineData(400, "This model does not support tools", QuotaFailureKind.ToolsUnsupported)]
	[InlineData(400, "messages: field required", QuotaFailureKind.Other)]
	[InlineData(503, "overloaded", QuotaFailureKind.ServerError)]
	[InlineData(0, "Rate limit reached, slow down", QuotaFailureKind.RateLimited)]
	[InlineData(0, "RESOURCE_EXHAUSTED: quota exceeded", QuotaFailureKind.QuotaExhausted)]
	public void Errors_are_classified(int status, string body, QuotaFailureKind expected)
	{
		Assert.Equal(expected, QuotaErrors.Classify(status, body));
	}

	[Fact]
	public void Only_quota_and_rate_limits_count_as_quota()
	{
		Assert.True(QuotaErrors.IsQuota(QuotaFailureKind.RateLimited));
		Assert.True(QuotaErrors.IsQuota(QuotaFailureKind.QuotaExhausted));
		Assert.True(QuotaErrors.IsQuota(QuotaFailureKind.PaymentRequired));
		Assert.False(QuotaErrors.IsQuota(QuotaFailureKind.Unauthorized));
		Assert.False(QuotaErrors.IsQuota(QuotaFailureKind.ServerError));
	}

	[Fact]
	public void A_daily_quota_waits_until_utc_midnight_and_a_rate_limit_a_minute()
	{
		var none = new Dictionary<string, string>();
		Assert.Equal(new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero), QuotaErrors.RetryTime(QuotaFailureKind.QuotaExhausted, none, "free-models-per-day", Now));
		Assert.Equal(Now.AddMinutes(1), QuotaErrors.RetryTime(QuotaFailureKind.RateLimited, none, "", Now));
		Assert.Equal(Now.AddSeconds(12), QuotaErrors.RetryTime(QuotaFailureKind.RateLimited, new Dictionary<string, string> { ["retry-after"] = "12" }, "", Now));
	}

	[Fact]
	public void A_429_from_the_cloud_client_is_read_with_its_body_and_retry_time_and_is_not_retried()
	{
		var handler = new FakeHandler(_ =>
		{
			var r = new HttpResponseMessage((HttpStatusCode)429)
			{
				Content = new StringContent("""{"error":{"message":"Rate limit exceeded: free-models-per-day","code":429}}""", Encoding.UTF8, "application/json"),
			};
			r.Headers.Add("Retry-After", "120");
			return r;
		});
		var client = CloudChatClient.Create("https://api.example.com/v1", "m", "k", new HttpClient(handler));
		var ex = Assert.ThrowsAny<Exception>(() => client.GetResponseAsync("hi").GetAwaiter().GetResult());
		var failure = QuotaErrors.FromException(ex, DateTimeOffset.UtcNow)!;
		Assert.Equal(QuotaFailureKind.QuotaExhausted, failure.Kind);
		Assert.Equal(429, failure.Status);
		Assert.Contains("free-models-per-day", failure.Message);
		Assert.InRange(failure.RetryAt!.Value - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(121));
		// The fallback moves on at once: the OpenAI client must not wait and retry a 429 by itself.
		Assert.Single(handler.Requests);
	}

	[Fact]
	public async Task The_cloud_client_reports_the_rate_limit_headers_of_each_answer()
	{
		var handler = new FakeHandler(_ =>
		{
			var r = new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent("""{"id":"x","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json"),
			};
			r.Headers.Add("x-ratelimit-remaining-requests", "99");
			r.Headers.Add("x-ratelimit-limit-requests", "100");
			return r;
		});
		QuotaSnapshot? seen = null;
		var client = CloudChatClient.Create("https://api.example.com/v1", "m", "k", new HttpClient(handler), (status, headers) =>
		{
			Assert.Equal(200, status);
			seen = RateLimitHeaders.Parse(headers, Now);
		});
		await client.GetResponseAsync("hi");
		Assert.Equal(99, seen!.RemainingRequests);
		Assert.Equal(100, seen.LimitRequests);
	}

	[Fact]
	public void Network_and_cancel_errors_are_told_apart()
	{
		Assert.Null(QuotaErrors.FromException(new OperationCanceledException(), Now));
		Assert.Equal(QuotaFailureKind.Network, QuotaErrors.FromException(new HttpRequestException("no route"), Now)!.Kind);
		Assert.Equal(QuotaFailureKind.RateLimited, QuotaErrors.FromException(new HttpRequestException("x", null, HttpStatusCode.TooManyRequests), Now)!.Kind);
		Assert.Equal(QuotaFailureKind.Other, QuotaErrors.FromException(new InvalidOperationException("boom"), Now)!.Kind);
	}

	// ---- credits ----

	[Fact]
	public void OpenRouter_key_info_gives_credits_and_the_free_tier()
	{
		var s = ProviderCredits.ParseOpenRouterKey("""{"data":{"label":"sk-or-v1-abc","limit":null,"limit_remaining":null,"usage":0,"is_free_tier":true}}""", Now)!;
		Assert.True(s.FreeTier);
		Assert.Null(s.CreditsRemaining);
		Assert.Equal(50, s.LimitRequests);

		var paid = ProviderCredits.ParseOpenRouterKey("""{"data":{"limit":10,"usage":2.5,"is_free_tier":false}}""", Now)!;
		Assert.Equal(7.5, paid.CreditsRemaining);
		Assert.Equal(1000, paid.LimitRequests);
		Assert.Null(ProviderCredits.ParseOpenRouterKey("not json", Now));
	}

	[Fact]
	public void Only_OpenRouter_has_a_credits_address()
	{
		Assert.Equal("https://openrouter.ai/api/v1/key", ProviderCredits.CreditsUrl("https://openrouter.ai/api/v1")!.ToString());
		Assert.Null(ProviderCredits.CreditsUrl("https://api.groq.com/openai/v1"));
	}
}
