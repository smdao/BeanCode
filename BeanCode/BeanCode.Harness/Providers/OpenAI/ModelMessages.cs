using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Providers.OpenAI;
using Microsoft.Extensions.AI;
namespace BeanCode.Sdk;

/// <summary>Something that happened to the cloud models. <see cref="ModelHub.Published"/> raises it, on any thread.</summary>
public interface IModelEvent
{
}

/// <summary>A request to the cloud models. Send it with <see cref="ModelHub.SendAsync{TResult}"/>; <typeparamref name="TResult"/> is what comes back.</summary>
/// <typeparam name="TResult">The kind of answer this command gets.</typeparam>
public interface IModelCommand<TResult> where TResult : ModelResult
{
}

// ---- results ----

/// <summary>The answer to a model command. <see cref="Problem"/> is set when the command could not be done at all.</summary>
public abstract record ModelResult
{
	/// <summary>A sentence for the user when the command could not be done (for example an unknown provider). Null when it was done.</summary>
	public string? Problem { get; init; }
}

/// <summary>The answer to <see cref="SaveProviders"/>.</summary>
/// <param name="Count">How many providers are saved now.</param>
/// <param name="ChoiceDropped">True when the model in use belonged to a provider that was removed, so no model is chosen now.</param>
public sealed record SaveProvidersResult(int Count, bool ChoiceDropped) : ModelResult;

/// <summary>The answer to <see cref="ChooseModel"/>.</summary>
/// <param name="Chosen">True when the model answered the check (or was not checked) and is now the one in use. When false, the model in use did not change.</param>
/// <param name="Kind">Why the check failed; <see cref="QuotaFailureKind.None"/> when it worked.</param>
/// <param name="Message">"Answered in 1.2 s", or why the model cannot chat now.</param>
/// <param name="RetryAt">When the model may work again (its quota resets); null when unknown.</param>
/// <param name="Elapsed">How long the check took.</param>
public sealed record ChooseModelResult(bool Chosen, QuotaFailureKind Kind, string Message, DateTimeOffset? RetryAt, TimeSpan Elapsed) : ModelResult;

/// <summary>The answer to <see cref="FetchCredits"/>.</summary>
/// <param name="Reported">How many providers reported their credits.</param>
public sealed record CreditsResult(int Reported) : ModelResult;

// ---- commands ----

/// <summary>
/// Replaces the saved cloud providers and their models. The facts of each model (<see cref="CloudModel"/>) are what the SDK uses to pick a
/// model of the same kind when the one in use runs out of free quota. The model in use is let go when its provider is no longer in the list.
/// </summary>
/// <param name="Providers">The providers, in the order the host shows them.</param>
public sealed record SaveProviders(IReadOnlyList<CloudProvider> Providers) : IModelCommand<SaveProvidersResult>;

/// <summary>
/// Makes a model of a saved provider the one the chat uses. With <paramref name="Check"/>, the model is first sent one tiny chat request
/// ("Reply with OK.", a few tokens) with the saved key, and it is chosen only when it answers; otherwise the answer says why and the model
/// in use stays. The quota the provider reports on the way is kept.
/// </summary>
/// <param name="ProviderId">The id of a saved provider.</param>
/// <param name="Model">The model id.</param>
/// <param name="Check">False chooses it without asking it (moving older settings over).</param>
public sealed record ChooseModel(string ProviderId, string Model, bool Check = true) : IModelCommand<ChooseModelResult>;

/// <summary>Asks the saved providers that report credits (OpenRouter) how much is left on the key; the quota lines show it then.</summary>
/// <param name="ProviderId">One provider; null for every saved one.</param>
public sealed record FetchCredits(string? ProviderId = null) : IModelCommand<CreditsResult>;

// ---- events ----

/// <summary>
/// The model in use ran out of free quota (or hit a rate limit) and the chat moved to another model of the same kind. A cloud model is
/// saved as the one in use; Apple Intelligence answers that turn only. The same news is in the query stream as a <see cref="ModelSwitchedMessage"/>.
/// </summary>
/// <param name="From">The model that failed.</param>
/// <param name="To">The model that answers instead.</param>
/// <param name="Kind">Why it failed.</param>
/// <param name="Reason">The provider's reason, as a sentence.</param>
/// <param name="RetryAt">When the failed model may work again; null when unknown.</param>
public sealed record ModelSwitched(CloudModelRef From, CloudModelRef To, QuotaFailureKind Kind, string Reason, DateTimeOffset? RetryAt) : IModelEvent;

/// <summary>A model was chosen with <see cref="ChooseModel"/>.</summary>
/// <param name="Model">The model in use now.</param>
public sealed record ModelChosen(CloudModelRef Model) : IModelEvent;

/// <summary>The saved providers changed.</summary>
/// <param name="Count">How many are saved now.</param>
/// <param name="ChoiceDropped">True when the model in use was let go with its provider.</param>
public sealed record ProvidersChanged(int Count, bool ChoiceDropped) : IModelEvent;

/// <summary>The quota of a model or provider changed (a reply's rate-limit headers, a failure, a check): quota lines can be read again.</summary>
public sealed record QuotaChanged() : IModelEvent;
