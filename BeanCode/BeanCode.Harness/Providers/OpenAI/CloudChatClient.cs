using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// The chat client for a cloud provider. The OpenAI client insists on a key, so the SDK's own builder sends the made-up key "not-needed"
/// when there is none. Some providers that work without a key (Kilo Code) answer that made-up key with "401 invalid token", so here a
/// provider without a key gets no Authorization header at all.
/// </summary>
internal static class CloudChatClient
{
	/// <param name="http">For tests: the client whose handler answers instead of the network.</param>
	/// <param name="onResponse">Called with the status and headers of every answer (also a refusal), so the rate-limit headers can be read.</param>
	public static IChatClient Create(string endpoint, string model, string? apiKey, HttpClient? http = null, Action<int, IReadOnlyList<KeyValuePair<string, string>>>? onResponse = null)
	{
		if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
			throw new ArgumentException("The endpoint must be a full URL.", nameof(endpoint));
		if (string.IsNullOrWhiteSpace(model))
			throw new ArgumentException("Give a model name.", nameof(model));

		var key = apiKey?.Trim() ?? "";
		var options = new OpenAIClientOptions { Endpoint = uri, NetworkTimeout = TimeSpan.FromMinutes(5) };
		if (http is not null)
			options.Transport = new HttpClientPipelineTransport(http);
		// A 429 or 402 is not retried here: the free quota is gone or the limit holds for a while, and FallbackChatClient moves the
		// request to another model instead of waiting. Other errors (5xx, timeouts) are retried as before.
		options.RetryPolicy = new NoQuotaRetryPolicy();
		if (key.Length == 0)
			options.AddPolicy(new DropAuthorizationPolicy(), PipelinePosition.BeforeTransport);
		if (onResponse is not null)
			options.AddPolicy(new ObserveResponsePolicy(onResponse), PipelinePosition.BeforeTransport);
		var client = new OpenAIClient(new ApiKeyCredential(key.Length == 0 ? "not-needed" : key), options);
		return client.GetChatClient(model).AsIChatClient();
	}

	// Runs after the key policy, just before the request is sent.
	sealed class DropAuthorizationPolicy : PipelinePolicy
	{
		public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
		{
			message.Request.Headers.Remove("Authorization");
			ProcessNext(message, pipeline, currentIndex);
		}

		public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
		{
			message.Request.Headers.Remove("Authorization");
			await ProcessNextAsync(message, pipeline, currentIndex);
		}
	}

	sealed class NoQuotaRetryPolicy() : ClientRetryPolicy(maxRetries: 2)
	{
		protected override bool ShouldRetry(PipelineMessage message, Exception? exception) =>
			message.Response?.Status is not (429 or 402) && base.ShouldRetry(message, exception);

		protected override async ValueTask<bool> ShouldRetryAsync(PipelineMessage message, Exception? exception) =>
			message.Response?.Status is not (429 or 402) && await base.ShouldRetryAsync(message, exception);
	}

	// Reads the headers of the answer once it is back (before the body is streamed).
	sealed class ObserveResponsePolicy(Action<int, IReadOnlyList<KeyValuePair<string, string>>> observe) : PipelinePolicy
	{
		public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
		{
			ProcessNext(message, pipeline, currentIndex);
			Report(message);
		}

		public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
		{
			await ProcessNextAsync(message, pipeline, currentIndex);
			Report(message);
		}

		void Report(PipelineMessage message)
		{
			if (message.Response is not { } response)
				return;
			try
			{
				observe(response.Status, [.. response.Headers]);
			}
			catch (Exception)
			{
				// Reading the quota must never break the request.
			}
		}
	}
}
