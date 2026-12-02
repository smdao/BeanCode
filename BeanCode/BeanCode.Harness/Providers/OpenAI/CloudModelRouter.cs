using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// Everything behind <see cref="ModelHub"/>: the saved providers and the model in use (<see cref="CloudModelStore"/>), the free quota
/// (<see cref="ModelQuotaTracker"/>), the check before a model is chosen (<see cref="ModelProbeService"/>) and the chat client that moves
/// to another model when the one in use runs out of free quota (<see cref="FallbackChatClient"/>).
/// </summary>
internal sealed class CloudModelRouter
{
	readonly Func<string, string?> _apiKey;
	readonly Action<IModelEvent> _publish;
	readonly Func<TimeSpan, CancellationToken, Task>? _delay;
	readonly Func<ModelTarget, IChatClient>? _create;
	readonly object _gate = new();
	FallbackTurn? _turn;
	readonly ModelTarget? _explicitLastResort;
	readonly bool _noLastResort;

	/// <summary>Creates the on-device model's chat client (BeanCode.Harness.EssentialsAI); null on builds without one.</summary>
	public Func<IChatClient>? OnDevice { get; set; }

	/// <summary>The model asked when no cloud model can answer: the on-device model where the build has one.</summary>
	ModelTarget? LastResort => _noLastResort ? null : _explicitLastResort ?? (OnDevice is not null ? ModelTarget.AppleIntelligence : null);

	/// <param name="dataPath">The data folder; null keeps everything in memory (tests).</param>
	/// <param name="apiKey">Gives the saved API key of a provider id; null or empty for none.</param>
	/// <param name="publish">Tells the host what happened.</param>
	/// <param name="http">For tests: answers the checks without the network.</param>
	/// <param name="clock">For tests: the time now.</param>
	/// <param name="lastResort">The model asked when no cloud model can answer; by default Apple Intelligence where the build has it.</param>
	/// <param name="create">For tests: makes the chat client of a model instead of the network one.</param>
	/// <param name="delay">For tests: waits before a short rate limit is retried.</param>
	public CloudModelRouter(string? dataPath, Func<string, string?> apiKey, Action<IModelEvent> publish, HttpClient? http = null,
		Func<DateTimeOffset>? clock = null, ModelTarget? lastResort = null, Func<ModelTarget, IChatClient>? create = null,
		Func<TimeSpan, CancellationToken, Task>? delay = null, bool noLastResort = false)
	{
		_apiKey = apiKey;
		_publish = publish;
		Store = new CloudModelStore(dataPath is null ? null : Path.Combine(dataPath, "cloud-models.json"));
		Tracker = new ModelQuotaTracker(dataPath is null ? null : Path.Combine(dataPath, "model-quota.json"), clock);
		Probe = http is null ? new ModelProbeService(Tracker) : new ModelProbeService(Tracker, http);
		_explicitLastResort = lastResort;
		_noLastResort = noLastResort;
		_create = create;
		_delay = delay;
		Tracker.Changed += () => _publish(new QuotaChanged());
	}

	public CloudModelStore Store { get; }

	public ModelQuotaTracker Tracker { get; }

	public ModelProbeService Probe { get; }

	public string KeyOf(string providerId) => _apiKey(providerId)?.Trim() ?? "";

	/// <summary>The model in use with its provider; null when none is chosen or its provider was removed.</summary>
	public ModelTarget? ActiveTarget()
	{
		if (Store.Active is not { } choice || Store.Find(choice.ProviderId) is not { } provider)
			return null;
		return Target(provider, choice.Model);
	}

	ModelTarget Target(CloudProvider provider, string model) =>
		new(provider.Id, provider.Name, provider.Endpoint, model, provider.Models.FirstOrDefault(m => m.Id == model),
			provider.KeyRequired && KeyOf(provider.Id).Length == 0);

	/// <summary>The turn in progress; one is started when a request comes before any query started one.</summary>
	public FallbackTurn Turn
	{
		get
		{
			lock (_gate)
				return _turn ??= new FallbackTurn { Primary = ActiveTarget() };
		}
	}

	/// <summary>Starts a new turn on the model in use now: every model may be tried once more.</summary>
	public void BeginTurn()
	{
		lock (_gate)
			_turn = new FallbackTurn { Primary = ActiveTarget() };
	}

	/// <summary>The chat client of the model in use, which moves to another model when its free quota runs out.</summary>
	public IChatClient CreateChatClient()
	{
		var client = new FallbackChatClient(() => Turn, CreateTargetClient, FindStandInsAsync, Tracker, LastResort, _delay);
		client.Switched += OnSwitched;
		return client;
	}

	IChatClient CreateTargetClient(ModelTarget target)
	{
		if (_create is not null)
			return _create(target);
		return target.IsOnDevice
			? (OnDevice ?? throw new PlatformNotSupportedException("This build has no on-device model."))()
			: CloudChatClient.Create(target.Endpoint, target.Model, KeyOf(target.ProviderId), onResponse: (_, headers) =>
			{
				if (RateLimitHeaders.Parse(headers, Tracker.Now) is { } snapshot)
					Tracker.Observe(target.ProviderId, target.Model, snapshot);
			});
	}

	/// <summary>Every model of the saved providers, ranked against the chosen one: the same provider first, then the others.</summary>
	Task<IReadOnlyList<ModelTarget>> FindStandInsAsync(ModelTarget chosen, QuotaFailureKind reason, IReadOnlySet<string> tried, CancellationToken ct)
	{
		var pool = new List<ModelTarget>();
		var current = chosen;
		foreach (var provider in Store.Providers)
			foreach (var model in provider.Models)
			{
				var target = Target(provider, model.Id);
				if (target.Same(chosen))
					current = target;
				pool.Add(target);
			}
		return Task.FromResult(FallbackPlanner.Rank(current, pool, Tracker, reason, tried));
	}

	void OnSwitched(ModelSwitch change)
	{
		// Apple Intelligence answers this turn only: the next message tries the cloud models again (their quota may be back by then).
		// A cloud model stays the one in use: the next message goes to it at once instead of to the one that ran out.
		if (!change.To.IsOnDevice)
			Store.SetActive(new CloudModelStore.Choice(change.To.ProviderId, change.To.Model));
		_publish(new ModelSwitched(change.From.Ref, change.To.Ref, change.Reason.Kind, change.Reason.Message, change.Reason.RetryAt));
	}

	/// <summary>Checks that the model can chat (unless <paramref name="check"/> is false) and makes it the one in use when it can.</summary>
	public async Task<ChooseModelResult> ChooseAsync(string providerId, string model, bool check, CancellationToken ct)
	{
		if (Store.Find(providerId) is not { } provider)
			return new ChooseModelResult(false, QuotaFailureKind.Other, $"There is no saved provider \"{providerId}\".", null, TimeSpan.Zero) { Problem = $"There is no saved provider \"{providerId}\"." };
		if (string.IsNullOrWhiteSpace(model))
			return new ChooseModelResult(false, QuotaFailureKind.ModelNotFound, "No model was given.", null, TimeSpan.Zero);
		var result = new ChooseModelResult(true, QuotaFailureKind.None, "", null, TimeSpan.Zero);
		if (check)
		{
			var probe = await Probe.ProbeAsync(provider.Id, provider.Endpoint, model, KeyOf(provider.Id), provider.KeyRequired, ct).ConfigureAwait(false);
			result = new ChooseModelResult(probe.Ok, probe.Kind, probe.Message, probe.RetryAt, probe.Elapsed);
			if (!probe.Ok)
				return result;
		}
		Store.SetActive(new CloudModelStore.Choice(provider.Id, model));
		BeginTurn();
		_publish(new ModelChosen(new CloudModelRef(provider.Id, provider.Name, model)));
		return result;
	}

	public SaveProvidersResult SaveProviders(IReadOnlyList<CloudProvider> providers)
	{
		var dropped = Store.SaveProviders(providers);
		_publish(new ProvidersChanged(Store.Providers.Count, dropped));
		return new SaveProvidersResult(Store.Providers.Count, dropped);
	}

	/// <summary>Asks the providers that report credits how much is left on the key (OpenRouter today).</summary>
	public async Task<CreditsResult> FetchCreditsAsync(string? providerId, CancellationToken ct)
	{
		var reported = 0;
		foreach (var provider in Store.Providers.Where(p => providerId is null || p.Id == providerId))
			if (await Probe.FetchCreditsAsync(provider.Id, provider.Endpoint, KeyOf(provider.Id), ct).ConfigureAwait(false) is not null)
				reported++;
		return new CreditsResult(reported);
	}
}
