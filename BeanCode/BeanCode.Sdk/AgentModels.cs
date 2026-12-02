using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.ClientModel;
using Microsoft.Extensions.AI;
using OpenAI;

namespace BeanCode.Sdk;

/// <summary>Ready-made models, so a program needs no other package to get an agent running.</summary>
public static class AgentModels
{
	/// <summary>True when this build can use the on-device Apple Intelligence model (macOS, iOS and Mac Catalyst builds).</summary>
	public static bool AppleIntelligenceSupported => AppleIntelligencePlatform.IsSupported;

	/// <summary>The on-device Apple Intelligence model. Needs macOS, iOS or Mac Catalyst 26 or later with Apple Intelligence turned on.</summary>
	public static IChatClient AppleIntelligence() => AppleIntelligencePlatform.Create();

	/// <summary>A model on any OpenAI-compatible server: OpenAI, Ollama, LM Studio, vLLM...</summary>
	public static IChatClient OpenAICompatible(string endpoint, string model, string? apiKey = null)
	{
		if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
			throw new ArgumentException("The endpoint must be a full URL, for example http://localhost:11434/v1.", nameof(endpoint));
		if (string.IsNullOrWhiteSpace(model))
			throw new ArgumentException("Give a model name.", nameof(model));

		// Local servers often accept any key, but the OpenAI client requires a non-empty one.
		var client = new OpenAIClient(new ApiKeyCredential(string.IsNullOrWhiteSpace(apiKey) ? "not-needed" : apiKey), new OpenAIClientOptions
		{
			Endpoint = uri,
			NetworkTimeout = TimeSpan.FromMinutes(5),
		});
		return client.GetChatClient(model).AsIChatClient();
	}

	/// <summary>
	/// The model ids an OpenAI-compatible server lists (<c>GET /models</c>), or null when it gives no usable list (an error, a timeout, an empty list): then any name may be tried.
	/// It makes no chat client, does not retry and gives up after a few seconds. A host asks once per endpoint and keeps the answer.
	/// </summary>
	public static async Task<IReadOnlyList<string>?> ListOpenAICompatibleModelsAsync(string endpoint, string? apiKey = null, CancellationToken cancellationToken = default)
	{
		if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
			return null;
		try
		{
			var client = new OpenAIClient(new ApiKeyCredential(string.IsNullOrWhiteSpace(apiKey) ? "not-needed" : apiKey), new OpenAIClientOptions
			{
				Endpoint = uri,
				NetworkTimeout = TimeSpan.FromSeconds(5),
				RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0),
			});
			var ids = (await client.GetOpenAIModelClient().GetModelsAsync(cancellationToken).ConfigureAwait(false)).Value.Select(m => m.Id).ToList();
			return ids.Count == 0 ? null : ids;
		}
		catch (Exception ex) when ((ex is OperationCanceledException && !cancellationToken.IsCancellationRequested) || ex is ClientResultException or System.Net.Http.HttpRequestException or TimeoutException or InvalidOperationException or System.Text.Json.JsonException)
		{
			return null;
		}
	}

	/// <summary>True when <paramref name="ids"/> (from <see cref="ListOpenAICompatibleModelsAsync"/>) has the model: names are compared ignoring case, and <c>name</c> equals <c>name:latest</c> (so <c>llama3</c> matches <c>llama3:latest</c> and the reverse).</summary>
	public static bool ModelListHas(IEnumerable<string> ids, string model)
	{
		static string Plain(string name) => name.Trim().EndsWith(":latest", StringComparison.OrdinalIgnoreCase) ? name.Trim()[..^":latest".Length] : name.Trim();
		var wanted = Plain(model);
		return ids.Any(id => string.Equals(Plain(id), wanted, StringComparison.OrdinalIgnoreCase));
	}

	/// <summary><see cref="AppleIntelligence"/> as an <see cref="IAgentModel"/>: ~4K-token limits and lazy tool loading.</summary>
	public static IAgentModel AppleIntelligenceModel() =>
		new DelegateAgentModel("apple-intelligence", () => AppleIntelligenceSupported, AppleIntelligence, AgentOptions.ForAppleIntelligence, lazyToolLoading: true);

	/// <summary>An <see cref="OpenAICompatible"/> server as an <see cref="IAgentModel"/>. It is always available; whether the server answers shows on the first query.</summary>
	/// <param name="runtime">Creates the limits for the agent loop. Null: <see cref="AgentOptions.ForOpenAICompatible"/>.</param>
	public static IAgentModel OpenAICompatibleModel(string endpoint, string model, string? apiKey = null, Func<AgentOptions>? runtime = null) =>
		new DelegateAgentModel(model, () => true, () => OpenAICompatible(endpoint, model, apiKey), runtime ?? (() => AgentOptions.ForOpenAICompatible()), lazyToolLoading: false);

	/// <summary>A chat client the host already has as an <see cref="IAgentModel"/>, with the limits and tool loading it picks.</summary>
	public static IAgentModel FromClient(string name, IChatClient client, AgentOptions runtime, bool lazyToolLoading)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(runtime);
		return new DelegateAgentModel(name, () => true, () => client, () => runtime, lazyToolLoading);
	}

	/// <summary>
	/// A small model that runs on the device, such as a BitNet build: the host supplies the chat client (it wraps the native library),
	/// and the agent gets limits sized to <paramref name="contextTokens"/> and lazy tool loading.
	/// </summary>
	/// <param name="name">A short name, for example "bitnet-b1.58-2b".</param>
	/// <param name="create">Creates the chat client. Called once, on the first query.</param>
	/// <param name="contextTokens">The model's context window in tokens.</param>
	/// <param name="isAvailable">Says whether the model can run now (the native library and model file are there). Null means always.</param>
	public static IAgentModel LocalModel(string name, Func<IChatClient> create, int contextTokens = 4_096, Func<bool>? isAvailable = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(create);
		return new DelegateAgentModel(name, isAvailable ?? (() => true), create, () => AgentOptions.ForSmallLocalModel(contextTokens), lazyToolLoading: true);
	}

	/// <summary>The first model in <paramref name="models"/> that <see cref="IAgentModel.IsAvailable"/>, for example BitNet first and Apple Intelligence as the fallback. Null when none is.</summary>
	public static IAgentModel? FirstAvailable(params IAgentModel[] models) => models.FirstOrDefault(m => m.IsAvailable);

	/// <summary>True for the Apple Intelligence client: it has a ~4K token window and runs tools inside one call.</summary>
	public static bool IsAppleIntelligence(IChatClient client) => AppleIntelligencePlatform.Owns(client);
}
