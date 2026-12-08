using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Xunit;
namespace BeanCode.Tests;

/// <summary>The quota tracker: what the pages show for a model and a provider, blocks, the daily counters and the file.</summary>
public class ModelQuotaTrackerTests
{
	DateTimeOffset _now = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

	ModelQuotaTracker Tracker(string? path = null) => new(path, () => _now);

	[Fact]
	public void Nothing_known_shows_nothing()
	{
		Assert.False(Tracker().Describe("groq", "m").HasText);
		Assert.False(Tracker().DescribeProvider("groq").HasText);
	}

	[Fact]
	public void Headers_show_what_is_left()
	{
		var t = Tracker();
		t.Observe("groq", "m", new QuotaSnapshot { RemainingRequests = 950, LimitRequests = 1000, RemainingTokens = 5_000, LimitTokens = 6_000, ObservedAt = _now });
		var view = t.Describe("groq", "m");
		Assert.Equal("Free left: 950/1,000 requests · 5,000/6,000 tokens · seen just now", view.Text);
		Assert.Equal(QuotaLevel.Ok, view.Level);
	}

	[Fact]
	public void Little_left_is_low_and_a_passed_reset_shows_the_whole_limit_again()
	{
		var t = Tracker();
		t.Observe("groq", "m", new QuotaSnapshot { RemainingRequests = 5, LimitRequests = 1000, RequestsResetAt = _now.AddMinutes(5), ObservedAt = _now });
		Assert.Equal(QuotaLevel.Low, t.Describe("groq", "m").Level);
		_now = _now.AddMinutes(6);
		Assert.StartsWith("Free left: 1,000/1,000 requests", t.Describe("groq", "m").Text);
		Assert.Equal(QuotaLevel.Ok, t.Describe("groq", "m").Level);
	}

	[Fact]
	public void The_catalog_limit_is_counted_down_with_what_was_used_today()
	{
		var t = Tracker();
		t.RecordUsage("groq", "m", 1200);
		t.RecordUsage("groq", "m", 800);
		var view = t.Describe("groq", "m", "30 RPM, 1,000 RPD, 8,000 TPM, 200,000 TPD");
		Assert.Equal("Free: 30 req/min · ~998/1,000 req/day left · 8,000 tok/min · ~198K/200K tok/day left", view.Text);
		Assert.Equal(QuotaLevel.Ok, view.Level);
	}

	[Fact]
	public void The_daily_counters_start_again_on_a_new_utc_day()
	{
		var t = Tracker();
		t.RecordUsage("or", "m", 10);
		Assert.Contains("~199/200", t.Describe("or", "m", "200 req/day").Text);
		_now = _now.AddDays(1);
		Assert.Contains("~200/200", t.Describe("or", "m", "200 req/day").Text);
	}

	[Fact]
	public void Usage_without_any_limit_is_shown_as_counted_here()
	{
		var t = Tracker();
		t.RecordUsage("x", "m", 25_000);
		Assert.Equal("Quota not reported · used 1 req, 25K tok today", t.Describe("x", "m").Text);
	}

	[Fact]
	public void A_quota_failure_blocks_the_model_until_its_reset_and_an_answer_clears_it()
	{
		var t = Tracker();
		t.RecordFailure("or", "m", new QuotaFailure(QuotaFailureKind.QuotaExhausted, 429, "Free quota used up", _now.AddHours(2)));
		Assert.True(t.IsBlocked("or", "m", out var reason));
		Assert.Contains("Free quota used up", reason);
		var view = t.Describe("or", "m", "200 req/day");
		Assert.Equal(QuotaLevel.Exhausted, view.Level);
		Assert.StartsWith("Free quota used up · try again", view.Text);

		_now = _now.AddHours(3);
		Assert.False(t.IsBlocked("or", "m", out _));

		t.RecordFailure("or", "m", new QuotaFailure(QuotaFailureKind.RateLimited, 429, "Rate limited", _now.AddMinutes(1)));
		t.RecordUsage("or", "m", 5);
		Assert.False(t.IsBlocked("or", "m", out _));
	}

	[Fact]
	public void A_network_failure_does_not_block()
	{
		var t = Tracker();
		t.RecordFailure("x", "m", new QuotaFailure(QuotaFailureKind.Network, 0, "offline"));
		Assert.False(t.IsBlocked("x", "m", out _));
	}

	[Fact]
	public void A_model_that_refused_tools_stays_marked()
	{
		var t = Tracker();
		t.RecordFailure("x", "m", new QuotaFailure(QuotaFailureKind.ToolsUnsupported, 400, "no tools"));
		Assert.True(t.RefusesTools("x", "m"));
		t.RecordUsage("x", "m", 1);
		Assert.True(t.RefusesTools("x", "m"));
	}

	[Fact]
	public void Headers_saying_nothing_is_left_block_the_model()
	{
		var t = Tracker();
		t.Observe("or", "m", new QuotaSnapshot { RemainingRequests = 0, LimitRequests = 50, RequestsResetAt = _now.AddHours(1), ObservedAt = _now });
		Assert.True(t.IsBlocked("or", "m", out _));
		_now = _now.AddHours(2);
		Assert.False(t.IsBlocked("or", "m", out _));
	}

	[Fact]
	public void The_provider_line_has_credits_usage_and_models_out_of_quota()
	{
		var t = Tracker();
		t.ObserveProvider("openrouter", new QuotaSnapshot { FreeTier = true, LimitRequests = 50, ObservedAt = _now });
		t.RecordUsage("openrouter", "a:free", 1000);
		t.RecordUsage("openrouter", "b:free", 0);
		t.RecordFailure("openrouter", "c:free", new QuotaFailure(QuotaFailureKind.QuotaExhausted, 429, "x", _now.AddHours(1)));
		t.RecordUsage("groq", "z", 1);
		var view = t.DescribeProvider("openrouter");
		Assert.Equal("Quota: free tier (50 free req/day) · 2 req · 1,000 tok used today · 1 model out of quota", view.Text);
		Assert.Equal(QuotaLevel.Low, view.Level);

		t.ObserveProvider("paid", new QuotaSnapshot { CreditsRemaining = 0, FreeTier = false, ObservedAt = _now });
		Assert.Equal(QuotaLevel.Exhausted, t.DescribeProvider("paid").Level);
		Assert.Equal("Quota: $0.00 credits left", t.DescribeProvider("paid").Text);
	}

	[Fact]
	public void What_is_known_is_kept_in_the_file()
	{
		var path = Path.Combine(Path.GetTempPath(), $"quota-{Guid.NewGuid():N}.json");
		try
		{
			var t = Tracker(path);
			t.RecordUsage("groq", "m", 42);
			t.RecordFailure("or", "x", new QuotaFailure(QuotaFailureKind.QuotaExhausted, 429, "gone", _now.AddHours(1)));
			t.ObserveProvider("or", new QuotaSnapshot { CreditsRemaining = 1.25, ObservedAt = _now });

			var again = Tracker(path);
			Assert.Equal(1, again.Get("groq", "m")!.RequestsToday);
			Assert.Equal(42, again.Get("groq", "m")!.TokensToday);
			Assert.True(again.IsBlocked("or", "x", out _));
			Assert.Equal(1.25, again.GetProvider("or")!.CreditsRemaining);
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Fact]
	public void A_damaged_file_starts_empty()
	{
		var path = Path.Combine(Path.GetTempPath(), $"quota-{Guid.NewGuid():N}.json");
		File.WriteAllText(path, "{ not json");
		try
		{
			Assert.Null(Tracker(path).Get("a", "b"));
		}
		finally
		{
			File.Delete(path);
		}
	}
}
