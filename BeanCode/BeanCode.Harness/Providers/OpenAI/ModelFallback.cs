using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Providers.OpenAI;

// Switching to another model of the same kind when the one in use runs out of free quota.

/// <summary>One model the chat can use: the provider, its address and the model, with what the catalog knows of it.</summary>
internal sealed record ModelTarget(string ProviderId, string ProviderName, string Endpoint, string Model, CloudModel? Info = null, bool KeyMissing = false)
{
	/// <summary>The on-device model, the last resort when no cloud model can answer.</summary>
	public static readonly ModelTarget AppleIntelligence = new("apple-intelligence", "on this device", "", "Apple Intelligence");

	public string Key => ModelQuotaTracker.Key(ProviderId, Model);

	/// <summary>"llama-3.3-70b · Groq".</summary>
	public string Label => IsOnDevice ? "Apple Intelligence (on this device)" : $"{Model} · {ProviderName}";

	public bool IsOnDevice => ReferenceEquals(this, AppleIntelligence) || ProviderId == AppleIntelligence.ProviderId;

	public bool Same(ModelTarget other) => string.Equals(Key, other.Key, StringComparison.Ordinal);

	/// <summary>The model as the host sees it.</summary>
	public CloudModelRef Ref => IsOnDevice ? CloudModelRef.OnDevice : new(ProviderId, ProviderName, Model);
}

/// <summary>The model the chat moved to, and why: told in the chat; a cloud model is also saved as the model in use.</summary>
internal sealed record ModelSwitch(ModelTarget From, ModelTarget To, QuotaFailure Reason);

/// <summary>
/// Picks the cloud models that can stand in for the one in use. Only models of the same kind: chat models that can see images when it
/// can, with a context window not much smaller. Only models that can chat now: not blocked in the <see cref="ModelQuotaTracker"/>, not
/// known to refuse tools, with a key when their provider needs one. Models of the same provider come first, then those of other
/// providers; within each, the same model family first, then the closest capabilities and context window, and a model that answered
/// lately before one never tried. Apple Intelligence is not here: <see cref="FallbackChatClient"/> keeps it for when this list runs out.
/// </summary>
internal static class FallbackPlanner
{
	/// <summary>The most models tried in one turn after the one in use failed.</summary>
	public const int MaxCandidates = 6;

	/// <summary>The most models of the provider in use among them, so models of other providers still get their turn.</summary>
	public const int MaxSameProvider = 3;

	public static IReadOnlyList<ModelTarget> Rank(ModelTarget current, IEnumerable<ModelTarget> pool, ModelQuotaTracker tracker, QuotaFailureKind reason, IReadOnlySet<string>? tried = null)
	{
		var info = current.Info;
		var caps = info?.Skills ?? ModelSkills.Text;
		var context = info?.Context ?? 0;
		var family = info?.Family ?? "";
		var now = tracker.Now;
		var same = new List<(ModelTarget Target, double Score)>();
		var other = new List<(ModelTarget Target, double Score)>();
		foreach (var c in pool)
		{
			if (c.Same(current) || c.IsOnDevice || tried?.Contains(c.Key) == true || c.KeyMissing)
				continue;
			if (c.Info is { IsChat: false })
				continue;
			if (tracker.IsBlocked(c.ProviderId, c.Model, out _) || tracker.RefusesTools(c.ProviderId, c.Model))
				continue;
			var cc = c.Info?.Skills ?? ModelSkills.Text;
			// It must see images if the model in use could: the conversation may hold one.
			if ((caps & ModelSkills.Vision) != 0 && (cc & ModelSkills.Vision) == 0)
				continue;
			var ctx = c.Info?.Context ?? 0;
			// The conversation must fit: no window under half of the current one (up to 128K, past which nearly nothing is that long).
			if (context > 0 && ctx > 0 && ctx < Math.Min(context, 131_072) / 2)
				continue;

			double score = 0;
			if (family.Length > 0 && string.Equals(family, c.Info?.Family, StringComparison.OrdinalIgnoreCase))
				score += 100;
			if (string.Equals(BaseName(current.Model), BaseName(c.Model), StringComparison.OrdinalIgnoreCase))
				score += 60;
			foreach (var flag in new[] { ModelSkills.Reasoning, ModelSkills.Code, ModelSkills.Audio, ModelSkills.Video })
				if ((caps & flag) != 0 && (cc & flag) != 0)
					score += 10;
			if (context > 0 && ctx > 0)
				score += 20.0 * Math.Min(context, ctx) / Math.Max(context, ctx);
			else if (ctx == 0)
				score -= 10;
			// Answered a probe or a message in the last day: it can most likely chat at once.
			if (tracker.Get(c.ProviderId, c.Model)?.LastOk is { } ok && now - ok < TimeSpan.FromDays(1))
				score += 25;
			if (c.Model.Contains("free", StringComparison.OrdinalIgnoreCase))
				score += 5;
			if (c.Info?.Released is { } released)
				score += Math.Clamp((released.Year - 2023) * 2, 0, 8);
			(string.Equals(c.ProviderId, current.ProviderId, StringComparison.Ordinal) ? same : other).Add((c, score));
		}
		static IEnumerable<ModelTarget> Best(List<(ModelTarget Target, double Score)> list) =>
			list.OrderByDescending(s => s.Score).ThenBy(s => s.Target.Key, StringComparer.Ordinal).Select(s => s.Target);
		return [.. Best(same).Take(MaxSameProvider).Concat(Best(other)).Take(MaxCandidates)];
	}

	// "meta-llama/llama-3.3-70b-instruct:free" → "llama-3.3-70b-instruct".
	static string BaseName(string id)
	{
		var name = id[(id.LastIndexOf('/') + 1)..];
		var colon = name.IndexOf(':');
		if (colon > 0) name = name[..colon];
		return name.EndsWith("-free", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;
	}
}

/// <summary>The models tried during one turn of the chat, so none is tried twice and the turn keeps the model it moved to.</summary>
internal sealed class FallbackTurn
{
	readonly HashSet<string> _tried = new(StringComparer.Ordinal);
	readonly Dictionary<string, int> _quotaFailures = new(StringComparer.Ordinal);

	/// <summary>The model chosen when the turn started; null when none is chosen.</summary>
	public ModelTarget? Primary { get; set; }

	/// <summary>The model the turn moved to; null while it uses the chosen one.</summary>
	public ModelTarget? Current { get; set; }

	public IReadOnlySet<string> Tried => _tried;

	/// <summary>Adds the model; false when it was already tried in this turn.</summary>
	public bool MarkTried(ModelTarget target)
	{
		lock (_tried)
			return _tried.Add(target.Key);
	}

	/// <summary>What failed this turn, said in the final error.</summary>
	public List<string> Failures { get; } = [];

	/// <summary>The first failure of the turn: the reason the chosen model was left.</summary>
	public QuotaFailure? First { get; set; }

	/// <summary>
	/// Counts a failure of a provider. Its account is taken as out of quota for the rest of the turn after "no credits" (402) or a second
	/// "free quota used up": its other models are then skipped and the turn goes on to other providers.
	/// </summary>
	public void CountFailure(ModelTarget target, QuotaFailure failure)
	{
		lock (_quotaFailures)
		{
			if (failure.Kind == QuotaFailureKind.PaymentRequired)
				_quotaFailures[target.ProviderId] = 2;
			else if (failure.Kind == QuotaFailureKind.QuotaExhausted)
				_quotaFailures[target.ProviderId] = _quotaFailures.GetValueOrDefault(target.ProviderId) + 1;
		}
	}

	public bool IsProviderExhausted(string providerId)
	{
		lock (_quotaFailures)
			return _quotaFailures.GetValueOrDefault(providerId) >= 2;
	}
}

/// <summary>Raised when the model in use and every model that could stand in for it failed.</summary>
internal sealed class ModelQuotaException(string message) : InvalidOperationException(message);

/// <summary>
/// The chat client of the cloud model in use. It sends each request to that model; when the model refuses with a quota or rate-limit
/// error (429, 402, "insufficient quota", "free tier exhausted"), or the tracker says it ran out, it marks it blocked until its reset and
/// sends the same request to the next model that <see cref="FallbackPlanner"/> picks, at most once per model per turn. The agent's loop
/// does not see the change: the answer just comes from the other model. <see cref="Switched"/> tells the router, which saves the new model
/// and says so in the chat (a <see cref="ModelSwitchedMessage"/>). A request that fails after part of the answer arrived is not sent again.
/// </summary>
internal sealed class FallbackChatClient : IChatClient
{
	readonly Func<FallbackTurn> _turnOf;
	readonly Func<ModelTarget, IChatClient> _create;
	readonly Func<ModelTarget, QuotaFailureKind, IReadOnlySet<string>, CancellationToken, Task<IReadOnlyList<ModelTarget>>> _candidates;
	readonly ModelQuotaTracker _tracker;
	readonly Func<TimeSpan, CancellationToken, Task> _delay;
	readonly ModelTarget? _lastResort;
	readonly Dictionary<string, IChatClient> _clients = new(StringComparer.Ordinal);

	/// <param name="turn">The turn in progress, read at each request: the router starts a new one with each query, holding the model chosen then.</param>
	/// <param name="create">Makes the chat client of a model.</param>
	/// <param name="candidates">The models that could stand in for the chosen one, the best first, leaving out the keys already tried
	/// (usually <see cref="FallbackPlanner.Rank"/> over the saved providers).</param>
	/// <param name="lastResort">The model asked when no cloud model can answer (<see cref="ModelTarget.AppleIntelligence"/> where it
	/// exists); null for none. It gets the last messages as plain text and no tools, so the answer fits its small window.</param>
	/// <param name="delay">For tests: waits before a short rate limit is retried.</param>
	public FallbackChatClient(Func<FallbackTurn> turn, Func<ModelTarget, IChatClient> create,
		Func<ModelTarget, QuotaFailureKind, IReadOnlySet<string>, CancellationToken, Task<IReadOnlyList<ModelTarget>>> candidates,
		ModelQuotaTracker tracker, ModelTarget? lastResort = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
	{
		_lastResort = lastResort;
		_turnOf = turn;
		_create = create;
		_candidates = candidates;
		_tracker = tracker;
		_delay = delay ?? Task.Delay;
	}

	/// <summary>For tests: one turn that starts on <paramref name="primary"/>.</summary>
	public FallbackChatClient(ModelTarget primary, Func<ModelTarget, IChatClient> create,
		Func<ModelTarget, QuotaFailureKind, IReadOnlySet<string>, CancellationToken, Task<IReadOnlyList<ModelTarget>>> candidates,
		ModelQuotaTracker tracker, FallbackTurn turn, ModelTarget? lastResort = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
		: this(() => turn, create, candidates, tracker, lastResort, delay)
	{
		turn.Primary ??= primary;
	}

	FallbackTurn _turn => _turnOf();

	ModelTarget _primary => _turn.Primary ?? throw new InvalidOperationException("No cloud model is chosen yet. Choose one first (ModelHub, ChooseModel).");

	/// <summary>Raised on the thread of the request when the chat moves to another model.</summary>
	public event Action<ModelSwitch>? Switched;

	/// <summary>The model the next request goes to.</summary>
	public ModelTarget Current => _turn.Current ?? _primary;

	public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
	{
		var list = messages as IList<ChatMessage> ?? [.. messages];
		var target = await StartAsync(cancellationToken);
		var waited = false;
		while (true)
		{
			try
			{
				var response = await Client(target).GetResponseAsync(Messages(list, target), For(options, target), cancellationToken);
				if (!target.IsOnDevice)
					_tracker.RecordUsage(target.ProviderId, target.Model, response.Usage?.TotalTokenCount ?? 0);
				return response;
			}
			catch (Exception ex) when (Failure(ex, target) is { } failure)
			{
				(target, waited) = await NextAsync(target, failure, waited, cancellationToken);
			}
		}
	}

	public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
		[EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		var list = messages as IList<ChatMessage> ?? [.. messages];
		var target = await StartAsync(cancellationToken);
		var waited = false;
		IAsyncEnumerator<ChatResponseUpdate>? stream = null;
		ChatResponseUpdate? first = null;
		// Until the first part of the answer arrives, a refusal can still go to another model.
		while (stream is null)
		{
			var candidate = Client(target).GetStreamingResponseAsync(Messages(list, target), For(options, target), cancellationToken).GetAsyncEnumerator(cancellationToken);
			QuotaFailure? failure = null;
			try
			{
				if (await candidate.MoveNextAsync())
					first = candidate.Current;
				stream = candidate;
			}
			catch (Exception ex) when (Failure(ex, target) is { } f)
			{
				failure = f;
			}
			if (failure is not null)
			{
				await candidate.DisposeAsync();
				(target, waited) = await NextAsync(target, failure, waited, cancellationToken);
			}
		}

		long tokens = 0;
		try
		{
			if (first is not null)
			{
				tokens += Tokens(first);
				yield return first;
				while (await stream.MoveNextAsync())
				{
					tokens += Tokens(stream.Current);
					yield return stream.Current;
				}
			}
		}
		finally
		{
			await stream.DisposeAsync();
		}
		if (!target.IsOnDevice)
			_tracker.RecordUsage(target.ProviderId, target.Model, tokens);
	}

	// Asked of the chosen cloud model, never of the last resort: the agent must keep treating this as a cloud client.
	public object? GetService(Type serviceType, object? serviceKey = null) =>
		serviceType.IsInstanceOfType(this) ? this : _turn.Primary is { } primary ? Client(primary).GetService(serviceType, serviceKey) : null;

	public void Dispose()
	{
		foreach (var client in _clients.Values)
			client.Dispose();
		_clients.Clear();
	}

	// The model to start with: the one the turn moved to, or the chosen one unless the tracker knows its quota ran out and another can answer.
	async Task<ModelTarget> StartAsync(CancellationToken ct)
	{
		var target = Current;
		_turn.MarkTried(target);
		if (!target.IsOnDevice && _tracker.IsBlocked(target.ProviderId, target.Model, out var reason)
			&& _tracker.Get(target.ProviderId, target.Model) is { } state && QuotaErrors.IsQuota(state.BlockedKind))
		{
			var failure = new QuotaFailure(state.BlockedKind, 0, reason, state.BlockedUntil);
			// Not a refusal seen now, so it is not recorded again. With no other model at all, the chosen one is asked anyway.
			if (await SwitchAsync(target, failure, ct) is { } next)
				return next;
			if (SwitchToLastResort(target, failure) is { } device)
				return device;
		}
		return target;
	}

	/// <summary>
	/// The model after <paramref name="failed"/>: another cloud model (the same provider first), else the same one after a short wait
	/// for a per-minute limit, else the last resort (Apple Intelligence). Throws when there is none.
	/// </summary>
	async Task<(ModelTarget Target, bool Waited)> NextAsync(ModelTarget failed, QuotaFailure failure, bool waited, CancellationToken ct)
	{
		if (!failed.IsOnDevice)
			_tracker.RecordFailure(failed.ProviderId, failed.Model, failure);
		if (await SwitchAsync(failed, failure, ct) is { } next)
			return (next, waited);

		// No other cloud model. A short per-minute limit is worth one wait on the same model.
		if (!waited && !failed.IsOnDevice && failure.Kind == QuotaFailureKind.RateLimited && failure.RetryAt is { } at && at - _tracker.Now is var wait && wait <= TimeSpan.FromSeconds(20))
		{
			await _delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait, ct);
			return (failed, true);
		}
		if (SwitchToLastResort(failed, failure) is { } device)
			return (device, waited);
		throw new ModelQuotaException(FinalMessage(failure));
	}

	// Moves the turn to the best cloud model not tried yet; null when there is none.
	async Task<ModelTarget?> SwitchAsync(ModelTarget failed, QuotaFailure failure, CancellationToken ct)
	{
		Note(failed, failure);
		// The chosen model and at most MaxCandidates stand-ins per turn: a turn never goes round in circles.
		if (failed.IsOnDevice || _turn.Tried.Count > FallbackPlanner.MaxCandidates)
			return null;
		foreach (var next in await _candidates(_primary, failure.Kind, _turn.Tried, ct))
		{
			// A provider whose account ran out this turn is skipped: its other models would be refused too.
			if (next.IsOnDevice || _turn.IsProviderExhausted(next.ProviderId) || !_turn.MarkTried(next))
				continue;
			_turn.Current = next;
			Switched?.Invoke(new ModelSwitch(failed, next, failure));
			return next;
		}
		return null;
	}

	ModelTarget? SwitchToLastResort(ModelTarget failed, QuotaFailure failure)
	{
		if (_lastResort is null || failed.IsOnDevice || !_turn.MarkTried(_lastResort))
			return null;
		_turn.Current = _lastResort;
		Switched?.Invoke(new ModelSwitch(failed, _lastResort, failure));
		return _lastResort;
	}

	void Note(ModelTarget failed, QuotaFailure failure)
	{
		var line = $"{failed.Label}: {failure.Message}";
		if (_turn.Failures.Count == 0 || _turn.Failures[^1] != line)
			_turn.Failures.Add(line);
		_turn.First ??= failure;
		_turn.CountFailure(failed, failure);
	}

	string FinalMessage(QuotaFailure failure)
	{
		var first = _turn.First ?? failure;
		var tried = _turn.Failures.Count <= 1 ? "" : " Tried: " + string.Join("; ", _turn.Failures) + ".";
		var retry = first.RetryAt is { } at ? $" Try again {ModelQuotaTracker.When(at, _tracker.Now)}," : " Try again later,";
		return $"{_primary.Label} cannot answer: {first.Message.TrimEnd('.')}. No other model of the same kind could take over.{tried}{retry} or choose another model.";
	}

	/// <summary>
	/// The failure that moves the request to another model, or null to let the error go up as it was. The chosen model moves only on a
	/// quota or rate-limit error; a stand-in is also skipped when its key, the model or its tools are refused. A network or server error is
	/// the same for every model of a provider and most likely passing: it goes up to the user as before.
	/// </summary>
	QuotaFailure? Failure(Exception ex, ModelTarget target)
	{
		if (ex is ModelQuotaException || QuotaErrors.FromException(ex, _tracker.Now) is not { } f)
			return null;
		// The last resort failing for any reason ends the turn with the full story, not with the device's own error.
		if (target.IsOnDevice)
			return new QuotaFailure(QuotaFailureKind.Other, 0, $"could not answer either ({ex.GetBaseException().Message.Split('\n')[0].Trim()})");
		if (f.IsQuota)
			return f;
		return !target.Same(_primary) && f.Kind is QuotaFailureKind.Unauthorized or QuotaFailureKind.ModelNotFound or QuotaFailureKind.ToolsUnsupported ? f : null;
	}

	IChatClient Client(ModelTarget target)
	{
		lock (_clients)
		{
			if (!_clients.TryGetValue(target.Key, out var client))
				_clients[target.Key] = client = _create(target);
			return client;
		}
	}

	static ChatOptions? For(ChatOptions? options, ModelTarget target)
	{
		if (options is null)
			return null;
		var copy = options.Clone();
		if (target.IsOnDevice)
		{
			// The tools of a cloud model do not fit a ~4K window: the on-device model answers in words only.
			copy.ModelId = null;
			copy.Tools = null;
			copy.ToolMode = null;
			copy.MaxOutputTokens = copy.MaxOutputTokens is { } max ? Math.Min(max, 1024) : null;
			return copy;
		}
		copy.ModelId = target.Model;
		return copy;
	}

	/// <summary>Characters of the conversation the on-device model gets (about 1,500 tokens, leaving room for its answer).</summary>
	public const int OnDeviceBudget = 6_000;

	/// <summary>
	/// The messages a model gets. A cloud model gets them as they are. The on-device model gets a short instruction and the last messages
	/// of the user and the assistant as plain text, as many as fit <see cref="OnDeviceBudget"/>; tool calls and results are left out.
	/// </summary>
	public static IList<ChatMessage> Messages(IList<ChatMessage> messages, ModelTarget target)
	{
		if (!target.IsOnDevice)
			return messages;
		var tail = new List<ChatMessage>();
		var used = 0;
		for (var i = messages.Count - 1; i >= 0; i--)
		{
			var m = messages[i];
			if (m.Role != ChatRole.User && m.Role != ChatRole.Assistant)
				continue;
			var text = m.Text?.Trim() ?? "";
			if (text.Length == 0)
				continue;
			if (used + text.Length > OnDeviceBudget)
			{
				if (tail.Count > 0)
					break;
				text = text[^OnDeviceBudget..];
			}
			tail.Insert(0, new ChatMessage(m.Role, text));
			used += text.Length;
		}
		tail.Insert(0, new ChatMessage(ChatRole.System,
			"You are a helpful assistant. The cloud model is out of free quota, so you answer on this device without tools. Answer the last message briefly and well."));
		return tail;
	}

	static long Tokens(ChatResponseUpdate update)
	{
		long total = 0;
		foreach (var usage in update.Contents.OfType<UsageContent>())
			total += usage.Details.TotalTokenCount ?? (usage.Details.InputTokenCount ?? 0) + (usage.Details.OutputTokenCount ?? 0);
		return total;
	}
}
