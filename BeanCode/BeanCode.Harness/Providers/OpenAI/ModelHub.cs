using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Providers.OpenAI;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// The cloud models: the providers the host selected and their models (<c>cloud-models.json</c> in the data folder), the model in use,
/// and the free quota of each (<c>model-quota.json</c>). Choosing a model checks first that it can chat (<see cref="ChooseModel"/>). With
/// <see cref="AgentClientOptions.UseCloudModels"/> the agent chats with the model in use, and when it runs out of free quota the chat moves on
/// its own to another model of the same kind: the same provider first, then other providers, and Apple Intelligence last where the build has
/// it. Each model is tried at most once per query, and a model that ran out is not asked again before its quota resets.
/// </summary>
/// <remarks>
/// The SDK never stores API keys: it asks the host for the key of a provider id each time it needs one, so the host keeps them in its own
/// secure store. Commands answer with a <see cref="ModelResult.Problem"/> text instead of throwing.
/// </remarks>
public sealed class ModelHub
{
	readonly CloudModelRouter _router;

	/// <summary>Creates the hub for the data folder. Nothing is read until it is first used, so this never throws.</summary>
	/// <param name="dataPath">The data folder; the files are kept there.</param>
	/// <param name="apiKey">Gives the API key saved for a provider id, or null or empty for none. Asked each time a key is needed.</param>
	public ModelHub(string dataPath, Func<string, string?>? apiKey = null)
	{
		_router = new CloudModelRouter(dataPath, apiKey ?? (_ => null), Publish);
	}

	/// <summary>For tests: a hub with a chosen network, clock and models.</summary>
	internal ModelHub(Func<string, string?> apiKey, string? dataPath = null, HttpClient? http = null, Func<DateTimeOffset>? clock = null,
		Func<ModelTarget, IChatClient>? create = null, Func<TimeSpan, CancellationToken, Task>? delay = null, bool noLastResort = false)
	{
		_router = new CloudModelRouter(dataPath, apiKey, Publish, http, clock, null, create, delay, noLastResort);
	}

	internal CloudModelRouter Router => _router;

	/// <summary>Raised after something happened (a model chosen, a switch, the quota changed), on any thread. A listener that throws does not stop the others.</summary>
	public event Action<IModelEvent>? Published;

	/// <summary>The saved providers with their models.</summary>
	public IReadOnlyList<CloudProvider> Providers => _router.Store.Providers;

	/// <summary>The model in use; null when none is chosen.</summary>
	public CloudModelRef? Active => _router.ActiveTarget()?.Ref;

	/// <summary>The provider of the model in use; null when none is chosen.</summary>
	public CloudProvider? ActiveProvider => _router.Store.Active is { } choice ? _router.Store.Find(choice.ProviderId) : null;

	/// <summary>The time now, as the quota lines count it.</summary>
	public DateTimeOffset Now => _router.Tracker.Now;

	/// <summary>
	/// Runs a command. The answer carries a <see cref="ModelResult.Problem"/> text instead of throwing; only
	/// <see cref="OperationCanceledException"/> comes out when <paramref name="ct"/> is cancelled.
	/// </summary>
	/// <typeparam name="TResult">The kind of answer the command gets.</typeparam>
	/// <param name="command">The command to run.</param>
	/// <param name="ct">Stops the work when cancelled.</param>
	public async Task<TResult> SendAsync<TResult>(IModelCommand<TResult> command, CancellationToken ct = default) where TResult : ModelResult
	{
		ModelResult result = command switch
		{
			SaveProviders save => _router.SaveProviders(save.Providers ?? []),
			ChooseModel choose => await _router.ChooseAsync(choose.ProviderId, choose.Model, choose.Check, ct).ConfigureAwait(false),
			FetchCredits credits => await _router.FetchCreditsAsync(credits.ProviderId, ct).ConfigureAwait(false),
			_ => throw new ArgumentException($"There is no handler for {command.GetType().Name}.", nameof(command)),
		};
		return (TResult)result;
	}

	/// <summary>
	/// The quota line of a model: "Free left: 12/50 requests · resets in 3 h", "Rate limited · try again in 40 s", or the free limit the
	/// host's catalog gives when the provider reported nothing yet. Empty when nothing is known.
	/// </summary>
	/// <param name="providerId">The provider id.</param>
	/// <param name="model">The model id.</param>
	/// <param name="freeLimit">The host's text of the free limit ("20 RPM, 50 RPD"), shown until the provider reports its own numbers.</param>
	public QuotaView Describe(string providerId, string model, string? freeLimit = null) => _router.Tracker.Describe(providerId, model, freeLimit);

	/// <summary>The quota line of a provider: its credits, and how many of its models are out of quota. Empty when nothing is known.</summary>
	/// <param name="providerId">The provider id.</param>
	public QuotaView DescribeProvider(string providerId) => _router.Tracker.DescribeProvider(providerId);

	/// <summary>"in 5 min", "at 14:00", "tomorrow at 07:00": when a time comes, from now.</summary>
	/// <param name="at">The time.</param>
	public string When(DateTimeOffset at) => ModelQuotaTracker.When(at, Now);

	/// <summary>The chat client of the model in use, moving to another model when its free quota runs out (what <see cref="AgentClientOptions.UseCloudModels"/> uses).</summary>
	internal IChatClient CreateChatClient() => _router.CreateChatClient();

	/// <summary>A new query starts: every model may be tried once more, starting from the model in use now.</summary>
	internal void BeginTurn() => _router.BeginTurn();

	/// <summary>Tells the host that the agent loop moved the request from the model in use to <paramref name="to"/> (the on-device model).</summary>
	internal void PublishSwitch(CloudModelRef to, Exception reason)
	{
		var failure = QuotaErrors.FromException(reason, _router.Tracker.Now);
		var from = Active ?? new CloudModelRef("", "Cloud model", "");
		Publish(new ModelSwitched(from, to, failure?.Kind ?? QuotaFailureKind.None, failure?.Message ?? reason.GetBaseException().Message, failure?.RetryAt));
	}

	void Publish(IModelEvent modelEvent)
	{
		if (Published is not { } listeners)
			return;
		foreach (var listener in listeners.GetInvocationList().Cast<Action<IModelEvent>>())
		{
			try
			{
				listener(modelEvent);
			}
			catch (Exception)
			{
				// A listener's error must not break the request that raised the event.
			}
		}
	}
}
