using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Providers.OpenAI;
using Microsoft.Extensions.AI;
namespace BeanCode.Sdk;

// The cloud models a host saved with ModelHub: the providers, their models, the model in use and the quota lines.

/// <summary>What a cloud model takes or does, as far as choosing a stand-in for it is concerned.</summary>
[Flags]
public enum ModelSkills
{
	None = 0,
	Text = 1,
	Vision = 2,
	Audio = 4,
	Video = 8,
	Code = 16,
	Reasoning = 32,
}

/// <summary>
/// One model of a cloud provider, with what is known of it. The facts are used to pick a model of the same kind when the one in use runs
/// out of free quota; a model whose facts are unknown is taken as a text chat model.
/// </summary>
/// <param name="Id">The model id the provider expects, for example <c>llama-3.3-70b-versatile</c>.</param>
public sealed record CloudModel(string Id)
{
	/// <summary>False for embedding, rerank, speech, image and safety models: they are never chosen to chat.</summary>
	public bool IsChat { get; init; } = true;

	public ModelSkills Skills { get; init; } = ModelSkills.Text;

	/// <summary>The context window in tokens; 0 when unknown.</summary>
	public int Context { get; init; }

	/// <summary>The model family (<c>llama</c>, <c>mistral</c>…); null when unknown.</summary>
	public string? Family { get; init; }

	/// <summary>When the model came out; null when unknown.</summary>
	public DateTime? Released { get; init; }
}

/// <summary>A cloud provider the host selected: an OpenAI-compatible address and the models it serves.</summary>
/// <param name="Id">A short stable id, for example <c>groq</c>. The API key is asked for by this id.</param>
/// <param name="Name">The name shown to the user.</param>
/// <param name="Endpoint">The OpenAI-compatible base address, ending before <c>/chat/completions</c>.</param>
/// <param name="KeyRequired">True when the provider refuses requests without a key; false when a key is optional or never used.</param>
/// <param name="Models">The models it serves.</param>
public sealed record CloudProvider(string Id, string Name, string Endpoint, bool KeyRequired, IReadOnlyList<CloudModel> Models)
{
	/// <summary>An icon name or address for the host's screens; the SDK does not use it.</summary>
	public string? Icon { get; init; }

	/// <summary>When the host last read the provider's model list.</summary>
	public DateTime FetchedAt { get; init; }
}

/// <summary>A model the chat can use: a cloud model of a saved provider, or the on-device model (<see cref="OnDevice"/>).</summary>
/// <param name="ProviderId">The provider's id; <c>apple-intelligence</c> for the on-device model.</param>
/// <param name="ProviderName">The provider's name.</param>
/// <param name="Model">The model id.</param>
public sealed record CloudModelRef(string ProviderId, string ProviderName, string Model)
{
	/// <summary>Apple Intelligence on this device: the last resort when no cloud model can answer.</summary>
	public static readonly CloudModelRef OnDevice = new("apple-intelligence", "on this device", "Apple Intelligence");

	public bool IsOnDevice => ProviderId == OnDevice.ProviderId;

	/// <summary>"llama-3.3-70b · Groq", or "Apple Intelligence (on this device)".</summary>
	public string Label => IsOnDevice ? "Apple Intelligence (on this device)" : $"{Model} · {ProviderName}";
}

/// <summary>Why a model request (or the check before choosing a model) failed.</summary>
public enum QuotaFailureKind
{
	None,

	/// <summary>Too many requests for now (HTTP 429): a per-minute or per-hour limit.</summary>
	RateLimited,

	/// <summary>The free quota is used up ("insufficient quota", "free tier exhausted", a daily limit).</summary>
	QuotaExhausted,

	/// <summary>No credits left (HTTP 402).</summary>
	PaymentRequired,

	/// <summary>The key is missing, wrong or not allowed (HTTP 401/403).</summary>
	Unauthorized,

	/// <summary>The provider does not serve this model (HTTP 404, or 400 "model not found").</summary>
	ModelNotFound,

	/// <summary>The model refused the tool list the agent sends.</summary>
	ToolsUnsupported,

	/// <summary>The provider needs a key and none is saved.</summary>
	NoKey,

	Network,

	Timeout,

	/// <summary>HTTP 5xx.</summary>
	ServerError,

	Other,
}

/// <summary>How much of a model's free quota is left, for the colour of its quota line.</summary>
public enum QuotaLevel { Unknown, Ok, Low, Exhausted }

/// <summary>The quota line of a model or provider: its text and how worrying it is.</summary>
public sealed record QuotaView(string Text, QuotaLevel Level)
{
	public static readonly QuotaView None = new("", QuotaLevel.Unknown);

	public bool HasText => Text.Length > 0;
}
