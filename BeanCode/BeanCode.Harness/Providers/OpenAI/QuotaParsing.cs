using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.ClientModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeanCode.Harness.Providers.OpenAI;

// What a provider tells about the free quota of a model, and why a request failed.

/// <summary>The free quota of one model as the provider last reported it (rate-limit headers, a credits endpoint, a probe).</summary>
internal sealed record QuotaSnapshot
{
	public long? RemainingRequests { get; init; }

	public long? LimitRequests { get; init; }

	public DateTimeOffset? RequestsResetAt { get; init; }

	public long? RemainingTokens { get; init; }

	public long? LimitTokens { get; init; }

	public DateTimeOffset? TokensResetAt { get; init; }

	/// <summary>Money left on the key (OpenRouter <c>limit_remaining</c>), in US dollars.</summary>
	public double? CreditsRemaining { get; init; }

	/// <summary>True when the provider says the key is on its free tier.</summary>
	public bool? FreeTier { get; init; }

	/// <summary>When the response was seen.</summary>
	public DateTimeOffset ObservedAt { get; init; }

	[System.Text.Json.Serialization.JsonIgnore]
	public bool IsEmpty => RemainingRequests is null && LimitRequests is null && RemainingTokens is null && LimitTokens is null && CreditsRemaining is null && FreeTier is null;

	/// <summary>True when the provider says nothing is left now (a reset still ahead).</summary>
	public bool IsExhausted(DateTimeOffset now) =>
		(RemainingRequests <= 0 && (RequestsResetAt is null || RequestsResetAt > now))
		|| (RemainingTokens <= 0 && (TokensResetAt is null || TokensResetAt > now));

	/// <summary>The time the exhausted part comes back, when known.</summary>
	[System.Text.Json.Serialization.JsonIgnore]
	public DateTimeOffset? ResetAt => (RemainingRequests <= 0 ? RequestsResetAt : null) ?? (RemainingTokens <= 0 ? TokensResetAt : null) ?? RequestsResetAt ?? TokensResetAt;
}

/// <summary>One free limit the catalog records for a model ("30 RPM", "1,000 RPD", "200,000 TPD", "200 req/day").</summary>
internal sealed record FreeLimit(bool Tokens, QuotaWindow Window, long Amount)
{
	public string Text => $"{Amount:N0} {(Tokens ? "tokens" : "requests")}/{Window.ToString().ToLowerInvariant()}";
}

internal enum QuotaWindow { Minute, Hour, Day, Week, Month }

/// <summary>Reads the free limits the catalog records as text (<c>rateLimit</c> in cloud-providers.json).</summary>
internal static partial class FreeLimits
{
	// "30 RPM", "1,000 RPD", "8,000 TPM", "200K TPD", "200 req/day", "250 req/hr", "~1M tokens/month", "500K TPM", "1 RPS".
	[GeneratedRegex(@"(?<n>\d[\d,\.]*)\s*(?<k>[KkMm])?\s*(?:(?<abbr>RP[SMHD]|TP[SMHD])\b|(?<unit>req(?:uests?)?|tokens?|tok)\s*(?:/|per\s+)\s*(?<win>s(?:ec(?:ond)?)?|min(?:ute)?|h(?:ou)?r|hour|day|d|week|wk|month|mo)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex LimitPattern();

	public static IReadOnlyList<FreeLimit> Parse(string? text)
	{
		if (string.IsNullOrWhiteSpace(text))
			return [];
		var list = new List<FreeLimit>();
		foreach (Match m in LimitPattern().Matches(text))
		{
			if (!double.TryParse(m.Groups["n"].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
				continue;
			n *= m.Groups["k"].Value.ToUpperInvariant() switch { "K" => 1_000, "M" => 1_000_000, _ => 1 };
			bool tokens;
			QuotaWindow window;
			if (m.Groups["abbr"].Success)
			{
				var abbr = m.Groups["abbr"].Value.ToUpperInvariant();
				tokens = abbr[0] == 'T';
				// "1 RPS" is kept as a per-minute limit: the pages show nothing finer.
				(window, n) = abbr[2] switch { 'S' => (QuotaWindow.Minute, n * 60), 'M' => (QuotaWindow.Minute, n), 'H' => (QuotaWindow.Hour, n), _ => (QuotaWindow.Day, n) };
			}
			else
			{
				tokens = m.Groups["unit"].Value.StartsWith("tok", StringComparison.OrdinalIgnoreCase);
				var win = m.Groups["win"].Value.ToLowerInvariant();
				(window, n) = win switch
				{
					_ when win.StartsWith('s') => (QuotaWindow.Minute, n * 60),
					_ when win.StartsWith("mi") => (QuotaWindow.Minute, n),
					_ when win.StartsWith('h') => (QuotaWindow.Hour, n),
					_ when win.StartsWith('w') => (QuotaWindow.Week, n),
					_ when win.StartsWith("mo") => (QuotaWindow.Month, n),
					_ => (QuotaWindow.Day, n),
				};
			}
			if (n >= 1)
				list.Add(new FreeLimit(tokens, window, (long)Math.Round(n)));
		}
		return list;
	}
}

/// <summary>Reads the rate-limit headers providers send with every answer (OpenAI, Groq, Cerebras, OpenRouter, Mistral, Anthropic styles).</summary>
internal static partial class RateLimitHeaders
{
	[GeneratedRegex(@"(?<v>\d+(?:\.\d+)?)(?<u>ms|s|m|h|d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex DurationPart();

	/// <summary>The snapshot the headers describe; null when they hold no rate-limit header.</summary>
	public static QuotaSnapshot? Parse(IEnumerable<KeyValuePair<string, string>> headers, DateTimeOffset now)
	{
		var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var (key, value) in headers)
			h.TryAdd(key, value);

		// Requests: a daily limit wins over a per-minute one when both are sent (Cerebras), because the daily one is the free quota.
		var remReq = Number(h, "x-ratelimit-remaining-requests-day", "x-ratelimit-remaining-requests", "x-ratelimit-remaining", "ratelimit-remaining", "anthropic-ratelimit-requests-remaining", "x-ratelimit-remaining-req-minute");
		var limReq = Number(h, "x-ratelimit-limit-requests-day", "x-ratelimit-limit-requests", "x-ratelimit-limit", "ratelimit-limit", "anthropic-ratelimit-requests-limit", "x-ratelimit-limit-req-minute");
		var resetReq = Reset(h, now, "x-ratelimit-reset-requests-day", "x-ratelimit-reset-requests", "x-ratelimit-reset", "ratelimit-reset", "anthropic-ratelimit-requests-reset");
		var remTok = Number(h, "x-ratelimit-remaining-tokens-day", "x-ratelimit-remaining-tokens", "x-ratelimit-remaining-tokens-minute", "anthropic-ratelimit-tokens-remaining", "x-ratelimit-remaining-tokens-month");
		var limTok = Number(h, "x-ratelimit-limit-tokens-day", "x-ratelimit-limit-tokens", "x-ratelimit-limit-tokens-minute", "anthropic-ratelimit-tokens-limit", "x-ratelimit-limit-tokens-month");
		var resetTok = Reset(h, now, "x-ratelimit-reset-tokens-day", "x-ratelimit-reset-tokens", "x-ratelimit-reset-tokens-minute", "anthropic-ratelimit-tokens-reset");

		// Retry-After says when the refused request may be sent again: it is the reset of whatever ran out.
		var retry = RetryAfter(h, now);
		if (retry is not null)
		{
			if (remReq is null && remTok is null)
				remReq = 0;
			if (remReq <= 0)
				resetReq ??= retry;
			if (remTok <= 0)
				resetTok ??= retry;
		}

		var snapshot = new QuotaSnapshot
		{
			RemainingRequests = remReq,
			LimitRequests = limReq,
			RequestsResetAt = resetReq,
			RemainingTokens = remTok,
			LimitTokens = limTok,
			TokensResetAt = resetTok,
			ObservedAt = now,
		};
		return snapshot.IsEmpty ? null : snapshot;
	}

	/// <summary>The time in a <c>Retry-After</c> or <c>retry-after-ms</c> header.</summary>
	public static DateTimeOffset? RetryAfter(IReadOnlyDictionary<string, string> h, DateTimeOffset now)
	{
		if (h.TryGetValue("retry-after-ms", out var ms) && double.TryParse(ms, NumberStyles.Float, CultureInfo.InvariantCulture, out var msv))
			return now.AddMilliseconds(msv);
		if (h.TryGetValue("retry-after", out var ra))
		{
			if (double.TryParse(ra, NumberStyles.Float, CultureInfo.InvariantCulture, out var sec))
				return now.AddSeconds(sec);
			if (DateTimeOffset.TryParse(ra, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
				return at;
		}
		return null;
	}

	static long? Number(Dictionary<string, string> h, params string[] names)
	{
		foreach (var name in names)
			if (h.TryGetValue(name, out var v) && double.TryParse(v.Split(',')[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
				return (long)Math.Floor(n);
		return null;
	}

	static DateTimeOffset? Reset(Dictionary<string, string> h, DateTimeOffset now, params string[] names)
	{
		foreach (var name in names)
			if (h.TryGetValue(name, out var v) && ParseReset(v, now) is { } at)
				return at;
		return null;
	}

	/// <summary>
	/// A reset value: a duration ("1s", "6m0s", "20ms", "2h30m"), a number of seconds ("30"), a Unix time in seconds or milliseconds
	/// (OpenRouter sends milliseconds), or a date ("2026-11-17T10:00:00Z").
	/// </summary>
	public static DateTimeOffset? ParseReset(string value, DateTimeOffset now)
	{
		var v = value.Trim();
		if (v.Length == 0)
			return null;
		if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
		{
			if (n > 100_000_000_000)   // Unix milliseconds
				return DateTimeOffset.FromUnixTimeMilliseconds((long)n);
			if (n > 1_000_000_000)     // Unix seconds
				return DateTimeOffset.FromUnixTimeSeconds((long)n);
			return now.AddSeconds(n);
		}
		var parts = DurationPart().Matches(v);
		if (parts.Count > 0 && string.Concat(parts.Select(p => p.Value)).Length == v.Length)
		{
			var total = TimeSpan.Zero;
			foreach (Match p in parts)
			{
				var x = double.Parse(p.Groups["v"].Value, CultureInfo.InvariantCulture);
				total += p.Groups["u"].Value.ToLowerInvariant() switch
				{
					"ms" => TimeSpan.FromMilliseconds(x),
					"s" => TimeSpan.FromSeconds(x),
					"m" => TimeSpan.FromMinutes(x),
					"h" => TimeSpan.FromHours(x),
					_ => TimeSpan.FromDays(x),
				};
			}
			return now + total;
		}
		return DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
	}
}

/// <summary>A failed model request, said as a kind, a sentence and the time the model may answer again.</summary>
internal sealed record QuotaFailure(QuotaFailureKind Kind, int Status, string Message, DateTimeOffset? RetryAt = null)
{
	/// <summary>The free quota or the rate limit stopped the request: another model may answer.</summary>
	public bool IsQuota => QuotaErrors.IsQuota(Kind);
}

/// <summary>Sorts the errors of model requests into <see cref="QuotaFailureKind"/>.</summary>
internal static class QuotaErrors
{
	/// <summary>Headers by name, ignoring case. A header sent twice (Server-Timing often is) keeps its first value.</summary>
	public static Dictionary<string, string> HeaderMap(IEnumerable<KeyValuePair<string, string>> headers)
	{
		var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var (key, value) in headers)
			map.TryAdd(key, value);
		return map;
	}

	public static bool IsQuota(QuotaFailureKind kind) => kind is QuotaFailureKind.RateLimited or QuotaFailureKind.QuotaExhausted or QuotaFailureKind.PaymentRequired;

	static readonly string[] ExhaustedWords =
	[
		"insufficient_quota", "insufficient quota", "quota exceeded", "exceeded your current quota", "exceeded your quota", "quota_exceeded",
		"free tier", "free-tier", "free quota", "free limit", "free usage", "usage limit reached", "free-models-per-day", "per day", "per-day", "daily limit", "daily quota", "requests per day",
		"tokens per day", "out of credits", "insufficient credits", "insufficient balance", "credit balance", "no credits", "billing", "resource_exhausted",
		"resource has been exhausted", "limit exceeded for today", "monthly limit",
	];

	static readonly string[] RateWords = ["rate limit", "rate_limit", "ratelimit", "too many requests", "requests per minute", "tokens per minute", "slow down"];

	/// <summary>Classifies an HTTP status and the error body (or message) the provider sent.</summary>
	public static QuotaFailureKind Classify(int status, string? body)
	{
		var text = (body ?? "").ToLowerInvariant();
		bool Has(params string[] words) => words.Any(w => text.Contains(w, StringComparison.Ordinal));
		var exhausted = Has(ExhaustedWords);
		switch (status)
		{
			case 402:
				return QuotaFailureKind.PaymentRequired;
			case 429:
				return exhausted ? QuotaFailureKind.QuotaExhausted : QuotaFailureKind.RateLimited;
			case 401:
				return QuotaFailureKind.Unauthorized;
			case 403:
				return exhausted ? QuotaFailureKind.QuotaExhausted : QuotaFailureKind.Unauthorized;
			case 404:
				return Has("tool", "function") && Has("support") ? QuotaFailureKind.ToolsUnsupported : QuotaFailureKind.ModelNotFound;
			case 408 or 504:
				return QuotaFailureKind.Timeout;
		}
		if (status is >= 400 and < 500)
		{
			if (exhausted)
				return QuotaFailureKind.QuotaExhausted;
			if (Has("tool", "function call", "function_call") && Has("not support", "does not support", "unsupported", "not enabled", "not available"))
				return QuotaFailureKind.ToolsUnsupported;
			if (Has("model") && Has("not found", "does not exist", "not exist", "invalid model", "unknown model", "no such model", "not available", "not supported", "decommissioned", "deprecated"))
				return QuotaFailureKind.ModelNotFound;
			return QuotaFailureKind.Other;
		}
		if (status >= 500)
			return exhausted ? QuotaFailureKind.QuotaExhausted : QuotaFailureKind.ServerError;
		// No status: the words alone.
		if (exhausted)
			return QuotaFailureKind.QuotaExhausted;
		if (Has(RateWords) || Has("http 429", "status 429", "429 too many"))
			return QuotaFailureKind.RateLimited;
		if (Has("http 402", "payment required"))
			return QuotaFailureKind.PaymentRequired;
		return QuotaFailureKind.Other;
	}

	/// <summary>
	/// Reads a failed model request: the OpenAI client's <see cref="ClientResultException"/> (status, body and headers), an
	/// <see cref="HttpRequestException"/>, or only the words of a message. Null for a cancellation.
	/// </summary>
	public static QuotaFailure? FromException(Exception ex, DateTimeOffset now)
	{
		for (var e = ex; e is not null; e = e.InnerException)
		{
			switch (e)
			{
				case OperationCanceledException:
					return null;
				case ClientResultException { Status: > 0 } http:
				{
					var response = http.GetRawResponse();
					string? body = null;
					try { body = response?.Content?.ToString(); } catch (Exception) { }
					var headers = response?.Headers is { } hs ? HeaderMap(hs) : new Dictionary<string, string>();
					var kind = Classify(http.Status, (body ?? "") + " " + http.Message);
					var retry = RetryTime(kind, headers, body ?? http.Message, now);
					return new QuotaFailure(kind, http.Status, Sentence(kind, http.Status, ServerMessage(body) ?? FirstLine(http.Message)), retry);
				}
				case HttpRequestException { StatusCode: { } code } http:
				{
					var kind = Classify((int)code, http.Message);
					return new QuotaFailure(kind, (int)code, Sentence(kind, (int)code, FirstLine(http.Message)), RetryTime(kind, new Dictionary<string, string>(), http.Message, now));
				}
				case HttpRequestException http:
					return new QuotaFailure(QuotaFailureKind.Network, 0, FirstLine(http.Message));
				case TimeoutException:
					return new QuotaFailure(QuotaFailureKind.Timeout, 0, "The model did not answer in time.");
			}
		}
		var words = Classify(0, ex.Message);
		return new QuotaFailure(words, 0, FirstLine(ex.Message), IsQuota(words) ? RetryTime(words, new Dictionary<string, string>(), ex.Message, now) : null);
	}

	/// <summary>
	/// When the model may be asked again: the Retry-After or reset header, else a guess from the kind (a minute for a rate limit, the next
	/// UTC midnight for a daily quota, an hour for other quota errors, a day when credits ran out).
	/// </summary>
	public static DateTimeOffset RetryTime(QuotaFailureKind kind, IReadOnlyDictionary<string, string> headers, string? body, DateTimeOffset now)
	{
		if (RateLimitHeaders.RetryAfter(headers, now) is { } after && after > now)
			return after;
		if (RateLimitHeaders.Parse(headers, now) is { } snap && snap.ResetAt is { } reset && reset > now)
			return reset;
		var text = (body ?? "").ToLowerInvariant();
		return kind switch
		{
			QuotaFailureKind.RateLimited => now.AddMinutes(1),
			QuotaFailureKind.PaymentRequired => now.AddDays(1),
			_ when text.Contains("day", StringComparison.Ordinal) || text.Contains("daily", StringComparison.Ordinal) => new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero),
			QuotaFailureKind.QuotaExhausted => now.AddHours(1),
			QuotaFailureKind.ToolsUnsupported or QuotaFailureKind.ModelNotFound => now.AddDays(7),
			_ => now.AddMinutes(10),
		};
	}

	/// <summary>One sentence for the user.</summary>
	public static string Sentence(QuotaFailureKind kind, int status, string? detail)
	{
		var code = status > 0 ? $" (HTTP {status})" : "";
		var extra = string.IsNullOrWhiteSpace(detail) ? "" : $": {Trim(detail)}";
		return kind switch
		{
			QuotaFailureKind.RateLimited => $"Rate limited{code}{extra}",
			QuotaFailureKind.QuotaExhausted => $"Free quota used up{code}{extra}",
			QuotaFailureKind.PaymentRequired => $"No credits left{code}{extra}",
			QuotaFailureKind.Unauthorized => $"The API key was rejected{code}{extra}",
			QuotaFailureKind.ModelNotFound => $"The provider does not serve this model{code}{extra}",
			QuotaFailureKind.ToolsUnsupported => $"The model cannot use tools{code}{extra}",
			QuotaFailureKind.NoKey => "No API key is saved for this provider",
			QuotaFailureKind.Timeout => $"The model did not answer in time{code}",
			QuotaFailureKind.Network => $"Could not connect{extra}",
			QuotaFailureKind.ServerError => $"The provider had an error{code}{extra}",
			_ => $"The request failed{code}{extra}",
		};
	}

	/// <summary>The message in an OpenAI-style error body (<c>{"error":{"message":…}}</c>, <c>{"error":"…"}</c>, <c>{"message":…}</c>).</summary>
	public static string? ServerMessage(string? body)
	{
		if (string.IsNullOrWhiteSpace(body))
			return null;
		try
		{
			using var doc = JsonDocument.Parse(body);
			var root = doc.RootElement;
			if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
				root = root[0];
			if (root.ValueKind != JsonValueKind.Object)
				return null;
			if (root.TryGetProperty("error", out var e))
			{
				if (e.ValueKind == JsonValueKind.String)
					return e.GetString();
				if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
					return m.GetString();
			}
			if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
				return msg.GetString();
			if (root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String)
				return d.GetString();
		}
		catch (JsonException)
		{
			return FirstLine(body);
		}
		return null;
	}

	static string FirstLine(string text) => text.Split('\n')[0].Trim();

	static string Trim(string text)
	{
		var t = FirstLine(text);
		return t.Length > 160 ? t[..157] + "…" : t;
	}
}

/// <summary>Reads OpenRouter's <c>GET /api/v1/key</c>: credits left, whether the key is on the free tier, and what it used.</summary>
internal static class ProviderCredits
{
	/// <summary>The address that reports the credits of a key, for the providers known to have one. Null for the others.</summary>
	public static Uri? CreditsUrl(string endpoint) =>
		Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)
			? new Uri("https://openrouter.ai/api/v1/key")
			: null;

	public static QuotaSnapshot? ParseOpenRouterKey(string json, DateTimeOffset now)
	{
		try
		{
			using var doc = JsonDocument.Parse(json);
			var root = doc.RootElement;
			var data = root.TryGetProperty("data", out var d) ? d : root;
			if (data.ValueKind != JsonValueKind.Object)
				return null;
			double? Num(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
			var free = data.TryGetProperty("is_free_tier", out var f) && f.ValueKind is JsonValueKind.True or JsonValueKind.False ? f.GetBoolean() : (bool?)null;
			var remaining = Num("limit_remaining") ?? (Num("limit") is { } limit && Num("usage") is { } usage ? limit - usage : null);
			// The free tier has a daily request cap on :free models: 50 a day, 1000 once $10 of credits were bought.
			long? dailyCap = free switch { true => 50, false => 1000, _ => null };
			return new QuotaSnapshot
			{
				CreditsRemaining = remaining,
				FreeTier = free,
				LimitRequests = dailyCap,
				ObservedAt = now,
			};
		}
		catch (JsonException)
		{
			return null;
		}
	}
}
