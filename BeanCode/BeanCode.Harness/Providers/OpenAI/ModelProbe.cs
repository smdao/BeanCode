using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>What the probe of a model found: it answered, or why not, with the quota the provider reported on the way.</summary>
internal sealed record ProbeResult(bool Ok, QuotaFailureKind Kind, string Message, QuotaSnapshot? Quota, TimeSpan Elapsed, DateTimeOffset? RetryAt = null)
{
	public QuotaFailure? Failure => Ok ? null : new QuotaFailure(Kind, 0, Message, RetryAt);
}

/// <summary>
/// Checks that a cloud model can chat with the saved key before the user may choose it: one tiny chat request (a few tokens). It also
/// asks a provider that reports credits (OpenRouter's <c>/key</c>). Writes what it learns to the <see cref="ModelQuotaTracker"/>.
/// </summary>
internal sealed class ModelProbeService
{
	static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

	readonly HttpClient _http;
	readonly ModelQuotaTracker _tracker;
	readonly TimeSpan _limit;

	public ModelProbeService(ModelQuotaTracker tracker) : this(tracker, SharedHttp)
	{
	}

	/// <summary>For tests: a client whose handler answers without the network.</summary>
	public ModelProbeService(ModelQuotaTracker tracker, HttpClient http, TimeSpan? limit = null)
	{
		_tracker = tracker;
		_http = http;
		_limit = limit ?? TimeSpan.FromSeconds(20);
	}

	/// <summary>Sends "Reply with OK" to <paramref name="model"/> and reports whether it answered.</summary>
	/// <param name="keyRequired">The provider refuses requests without a key: none is sent and the probe fails at once.</param>
	public async Task<ProbeResult> ProbeAsync(string providerId, string endpoint, string model, string? apiKey, bool keyRequired, CancellationToken ct = default)
	{
		var watch = Stopwatch.StartNew();
		var key = apiKey?.Trim() ?? "";
		if (keyRequired && key.Length == 0)
			return Fail(providerId, model, new QuotaFailure(QuotaFailureKind.NoKey, 0, "No API key is saved for this provider.", null), watch, record: false);
		if (!Uri.TryCreate(endpoint.TrimEnd('/') + "/chat/completions", UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
			return Fail(providerId, model, new QuotaFailure(QuotaFailureKind.Other, 0, "The provider's address is not valid.", null), watch, record: false);

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeout.CancelAfter(_limit);
		try
		{
			var (status, body, headers) = await SendAsync(url, key, model, withMaxTokens: true, timeout.Token);
			// Some models refuse max_tokens (they want max_completion_tokens): ask once more without it.
			if (status == 400 && body.Contains("max_tokens", StringComparison.OrdinalIgnoreCase))
				(status, body, headers) = await SendAsync(url, key, model, withMaxTokens: false, timeout.Token);

			var now = _tracker.Now;
			var snapshot = RateLimitHeaders.Parse(headers, now);
			if (snapshot is not null)
				_tracker.Observe(providerId, model, snapshot);
			if (status is >= 200 and < 300)
			{
				if (!HasChoice(body))
					return Fail(providerId, model, new QuotaFailure(QuotaFailureKind.Other, status, "The provider answered, but not with a chat reply.", null), watch, record: false);
				_tracker.RecordProbeOk(providerId, model);
				return new ProbeResult(true, QuotaFailureKind.None, $"Answered in {watch.Elapsed.TotalSeconds:0.0} s", snapshot, watch.Elapsed);
			}
			var kind = QuotaErrors.Classify(status, body);
			var dict = QuotaErrors.HeaderMap(headers);
			var retry = QuotaErrors.RetryTime(kind, dict, body, now);
			var failure = new QuotaFailure(kind, status, QuotaErrors.Sentence(kind, status, QuotaErrors.ServerMessage(body)), retry);
			return Fail(providerId, model, failure, watch, record: true, snapshot);
		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested)
		{
			return Fail(providerId, model, new QuotaFailure(QuotaFailureKind.Timeout, 0, $"The model did not answer within {_limit.TotalSeconds:0} seconds.", null), watch, record: false);
		}
		catch (HttpRequestException)
		{
			return Fail(providerId, model, new QuotaFailure(QuotaFailureKind.Network, 0, $"Could not connect to {url.Authority}. Is there a connection?", null), watch, record: false);
		}
	}

	/// <summary>Asks a provider that reports credits (OpenRouter) how much is left on the key. Null for the others or on failure.</summary>
	public async Task<QuotaSnapshot?> FetchCreditsAsync(string providerId, string endpoint, string? apiKey, CancellationToken ct = default)
	{
		var key = apiKey?.Trim() ?? "";
		if (key.Length == 0 || ProviderCredits.CreditsUrl(endpoint) is not { } url)
			return null;
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeout.CancelAfter(TimeSpan.FromSeconds(10));
		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, url);
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
			using var response = await _http.SendAsync(request, timeout.Token);
			if (!response.IsSuccessStatusCode)
				return null;
			var snapshot = ProviderCredits.ParseOpenRouterKey(await response.Content.ReadAsStringAsync(timeout.Token), _tracker.Now);
			if (snapshot is not null)
				_tracker.ObserveProvider(providerId, snapshot);
			return snapshot;
		}
		catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
		{
			return null;
		}
	}

	async Task<(int Status, string Body, List<KeyValuePair<string, string>> Headers)> SendAsync(Uri url, string key, string model, bool withMaxTokens, CancellationToken ct)
	{
		var payload = new Dictionary<string, object>
		{
			["model"] = model,
			["messages"] = new[] { new Dictionary<string, string> { ["role"] = "user", ["content"] = "Reply with OK." } },
			["stream"] = false,
		};
		if (withMaxTokens)
			payload["max_tokens"] = 8;
		using var request = new HttpRequestMessage(HttpMethod.Post, url)
		{
			Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
		};
		if (key.Length > 0)
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
		using var response = await _http.SendAsync(request, ct);
		var body = await response.Content.ReadAsStringAsync(ct);
		var headers = response.Headers.Concat(response.Content.Headers)
			.Select(h => new KeyValuePair<string, string>(h.Key, string.Join(",", h.Value)))
			.ToList();
		return ((int)response.StatusCode, body, headers);
	}

	// A chat answer has "choices" (it may be empty text: a reasoning model can spend 8 tokens thinking).
	static bool HasChoice(string body)
	{
		try
		{
			using var doc = JsonDocument.Parse(body);
			return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("choices", out var c) && c.ValueKind == JsonValueKind.Array;
		}
		catch (JsonException)
		{
			return false;
		}
	}

	ProbeResult Fail(string providerId, string model, QuotaFailure failure, Stopwatch watch, bool record, QuotaSnapshot? snapshot = null)
	{
		if (record)
			_tracker.RecordFailure(providerId, model, failure);
		return new ProbeResult(false, failure.Kind, failure.Message, snapshot, watch.Elapsed, failure.RetryAt);
	}
}
