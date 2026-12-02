using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Globalization;
using System.Text.Json;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>What is known of one model's quota: the provider's last report, what was used here today, and whether it is blocked.</summary>
internal sealed class ModelQuotaState
{
	public QuotaSnapshot? Last { get; set; }

	/// <summary>The UTC day the counters below are for (<c>yyyy-MM-dd</c>).</summary>
	public string Day { get; set; } = "";

	public int RequestsToday { get; set; }

	public long TokensToday { get; set; }

	/// <summary>Not asked again before this time: its quota ran out, or it failed a probe.</summary>
	public DateTimeOffset? BlockedUntil { get; set; }

	public QuotaFailureKind BlockedKind { get; set; }

	public string? BlockedReason { get; set; }

	/// <summary>The model refused the tool list once: it is no fallback for the agent.</summary>
	public bool NoTools { get; set; }

	/// <summary>The last time a probe or a chat request got an answer.</summary>
	public DateTimeOffset? LastOk { get; set; }
}

/// <summary>
/// Keeps the free quota of every model used: rate-limit headers, credits, local counts of requests and tokens per UTC day, and
/// which models are blocked until when. The host reads it through ModelHub; the fallback in <see cref="FallbackChatClient"/> writes
/// it. Saved as a small JSON file in the data folder. Thread-safe: the network callbacks write from any thread.
/// </summary>
internal sealed class ModelQuotaTracker
{
	sealed class Data
	{
		public Dictionary<string, ModelQuotaState> Models { get; set; } = new(StringComparer.Ordinal);

		public Dictionary<string, QuotaSnapshot> Providers { get; set; } = new(StringComparer.Ordinal);
	}

	static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

	readonly string? _path;
	readonly Func<DateTimeOffset> _clock;
	readonly object _gate = new();
	Data _data = new();

	/// <param name="path">The file it is saved in; null keeps it in memory only (tests).</param>
	/// <param name="clock">For tests: the time now.</param>
	public ModelQuotaTracker(string? path = null, Func<DateTimeOffset>? clock = null)
	{
		_path = path;
		_clock = clock ?? (() => DateTimeOffset.UtcNow);
		Load();
	}

	/// <summary>Raised after anything changed (from any thread), so a page on show can redraw its quota lines.</summary>
	public event Action? Changed;

	public DateTimeOffset Now => _clock();

	public static string Key(string providerId, string model) => $"{providerId}/{model}";

	/// <summary>A copy of what is known of one model; null when nothing is.</summary>
	public ModelQuotaState? Get(string providerId, string model)
	{
		lock (_gate)
			return _data.Models.TryGetValue(Key(providerId, model), out var s) ? Copy(s) : null;
	}

	public QuotaSnapshot? GetProvider(string providerId)
	{
		lock (_gate)
			return _data.Providers.GetValueOrDefault(providerId);
	}

	/// <summary>The rate-limit headers of an answer (or a refusal) of this model.</summary>
	public void Observe(string providerId, string model, QuotaSnapshot snapshot) => Update(providerId, model, s =>
	{
		// A header that only says "retry later" keeps the limits seen before.
		s.Last = s.Last is null ? snapshot : snapshot with
		{
			LimitRequests = snapshot.LimitRequests ?? s.Last.LimitRequests,
			LimitTokens = snapshot.LimitTokens ?? s.Last.LimitTokens,
		};
		if (snapshot.IsExhausted(snapshot.ObservedAt) && snapshot.ResetAt is { } reset)
			Block(s, QuotaFailureKind.QuotaExhausted, reset, "The provider reports no free quota left");
	});

	public void ObserveProvider(string providerId, QuotaSnapshot snapshot)
	{
		lock (_gate)
		{
			_data.Providers[providerId] = snapshot;
			Save();
		}
		Changed?.Invoke();
	}

	/// <summary>One request answered: counted for today, with its tokens when the provider reported them.</summary>
	public void RecordUsage(string providerId, string model, long tokens) => Update(providerId, model, s =>
	{
		s.RequestsToday++;
		s.TokensToday += Math.Max(0, tokens);
		s.LastOk = Now;
		// It answered: whatever blocked it is over.
		if (s.BlockedUntil is not null && s.BlockedKind != QuotaFailureKind.ToolsUnsupported)
		{
			s.BlockedUntil = null;
			s.BlockedReason = null;
			s.BlockedKind = QuotaFailureKind.None;
		}
	});

	/// <summary>A probe succeeded: the model answers with the current key.</summary>
	public void RecordProbeOk(string providerId, string model) => Update(providerId, model, s =>
	{
		s.LastOk = Now;
		if (s.BlockedKind != QuotaFailureKind.ToolsUnsupported)
		{
			s.BlockedUntil = null;
			s.BlockedReason = null;
			s.BlockedKind = QuotaFailureKind.None;
		}
	});

	/// <summary>A request or a probe failed. Quota, key and model errors block the model until <see cref="QuotaFailure.RetryAt"/>.</summary>
	public void RecordFailure(string providerId, string model, QuotaFailure failure) => Update(providerId, model, s =>
	{
		switch (failure.Kind)
		{
			case QuotaFailureKind.ToolsUnsupported:
				s.NoTools = true;
				Block(s, failure.Kind, failure.RetryAt ?? Now.AddDays(7), failure.Message);
				break;
			case QuotaFailureKind.RateLimited or QuotaFailureKind.QuotaExhausted or QuotaFailureKind.PaymentRequired
				or QuotaFailureKind.Unauthorized or QuotaFailureKind.ModelNotFound or QuotaFailureKind.NoKey:
				Block(s, failure.Kind, failure.RetryAt ?? QuotaErrors.RetryTime(failure.Kind, new Dictionary<string, string>(), failure.Message, Now), failure.Message);
				break;
		}
	});

	/// <summary>True while the model should not be asked: blocked and the time not reached, or the provider reported nothing left.</summary>
	public bool IsBlocked(string providerId, string model, out string reason)
	{
		var now = Now;
		lock (_gate)
		{
			reason = "";
			if (!_data.Models.TryGetValue(Key(providerId, model), out var s))
				return false;
			if (s.BlockedUntil is { } until && until > now)
			{
				reason = $"{s.BlockedReason ?? "Blocked"} (until {Clock(until)})";
				return true;
			}
			if (s.Last is { } last && last.IsExhausted(now))
			{
				reason = "The provider reports no free quota left" + (last.ResetAt is { } r ? $" (until {Clock(r)})" : "");
				return true;
			}
			return false;
		}
	}

	public bool RefusesTools(string providerId, string model)
	{
		lock (_gate)
			return _data.Models.TryGetValue(Key(providerId, model), out var s) && s.NoTools;
	}

	/// <summary>
	/// The quota line of a model: what the provider last reported, else the catalog's free limit with what was used here today, else only
	/// what was used here. Empty when nothing is known.
	/// </summary>
	/// <param name="catalogLimit">The <c>rateLimit</c> text of the catalog for this model at this provider; empty when none.</param>
	public QuotaView Describe(string providerId, string model, string? catalogLimit = null)
	{
		var now = Now;
		ModelQuotaState? s;
		lock (_gate)
			s = _data.Models.TryGetValue(Key(providerId, model), out var found) ? Copy(found) : null;
		if (s is not null)
			Roll(s, now);

		if (s?.BlockedUntil is { } until && until > now)
			return new QuotaView($"{Label(s.BlockedKind)} · try again {When(until, now)}", QuotaLevel.Exhausted);

		var limits = FreeLimits.Parse(catalogLimit);
		if (s?.Last is { } last && now - last.ObservedAt < TimeSpan.FromDays(2))
		{
			var parts = new List<string>(3);
			var low = false;
			var exhausted = false;
			if (Part(last.RemainingRequests, last.LimitRequests, last.RequestsResetAt, "requests", now, ref low, ref exhausted) is { } r)
				parts.Add(r);
			if (Part(last.RemainingTokens, last.LimitTokens, last.TokensResetAt, "tokens", now, ref low, ref exhausted) is { } t)
				parts.Add(t);
			if (parts.Count > 0)
			{
				var text = "Free left: " + string.Join(" · ", parts) + $" · seen {Ago(last.ObservedAt, now)}";
				return new QuotaView(text, exhausted ? QuotaLevel.Exhausted : low ? QuotaLevel.Low : QuotaLevel.Ok);
			}
		}

		var used = s is { RequestsToday: > 0 } ? $"used {s.RequestsToday:N0} req{(s.TokensToday > 0 ? $", {Short(s.TokensToday)} tok" : "")} today" : "";
		if (limits.Count > 0)
		{
			// A daily limit can be counted down from what was used here; a per-minute limit is only shown.
			var parts = new List<string>(limits.Count);
			var level = QuotaLevel.Ok;
			foreach (var limit in limits)
			{
				var spent = limit.Window == QuotaWindow.Day && s is not null ? (limit.Tokens ? s.TokensToday : s.RequestsToday) : -1;
				if (spent >= 0)
				{
					var left = Math.Max(0, limit.Amount - spent);
					parts.Add($"~{Short(left)}/{Short(limit.Amount)} {(limit.Tokens ? "tok" : "req")}/day left");
					if (left == 0) level = QuotaLevel.Exhausted;
					else if (left < limit.Amount / 10 && level != QuotaLevel.Exhausted) level = QuotaLevel.Low;
				}
				else
				{
					parts.Add($"{Short(limit.Amount)} {(limit.Tokens ? "tok" : "req")}/{Unit(limit.Window)}");
				}
			}
			return new QuotaView("Free: " + string.Join(" · ", parts) + (used.Length > 0 && !parts.Any(p => p.Contains("left", StringComparison.Ordinal)) ? $" · {used}" : ""), level);
		}
		if (used.Length > 0)
			return new QuotaView($"Quota not reported · {used}", QuotaLevel.Unknown);
		return QuotaView.None;
	}

	/// <summary>The quota line of a provider: its credits (OpenRouter) and what its models used here today.</summary>
	public QuotaView DescribeProvider(string providerId)
	{
		var now = Now;
		QuotaSnapshot? credits;
		int requests = 0;
		long tokens = 0;
		var blocked = 0;
		var today = Day(now);
		lock (_gate)
		{
			credits = _data.Providers.GetValueOrDefault(providerId);
			foreach (var (key, s) in _data.Models)
			{
				if (!key.StartsWith(providerId + "/", StringComparison.Ordinal))
					continue;
				if (s.Day == today)
				{
					requests += s.RequestsToday;
					tokens += s.TokensToday;
				}
				if (s.BlockedUntil > now && IsQuota(s.BlockedKind))
					blocked++;
			}
		}
		var parts = new List<string>(3);
		var level = QuotaLevel.Unknown;
		if (credits is not null)
		{
			if (credits.FreeTier == true)
				parts.Add("free tier" + (credits.LimitRequests is { } cap ? $" ({cap:N0} free req/day)" : ""));
			if (credits.CreditsRemaining is { } money)
			{
				parts.Add(string.Create(CultureInfo.InvariantCulture, $"${money:0.00} credits left"));
				level = money <= 0 && credits.FreeTier != true ? QuotaLevel.Exhausted : QuotaLevel.Ok;
			}
			else if (credits.FreeTier is not null)
			{
				level = QuotaLevel.Ok;
			}
		}
		if (requests > 0)
			parts.Add($"{requests:N0} req{(tokens > 0 ? $" · {Short(tokens)} tok" : "")} used today");
		if (blocked > 0)
		{
			parts.Add(blocked == 1 ? "1 model out of quota" : $"{blocked} models out of quota");
			if (level != QuotaLevel.Exhausted)
				level = QuotaLevel.Low;
		}
		return parts.Count == 0 ? QuotaView.None : new QuotaView("Quota: " + string.Join(" · ", parts), level);
	}

	static bool IsQuota(QuotaFailureKind kind) => QuotaErrors.IsQuota(kind);

	static string? Part(long? remaining, long? limit, DateTimeOffset? reset, string what, DateTimeOffset now, ref bool low, ref bool exhausted)
	{
		if (remaining is null && limit is null)
			return null;
		// The window reset since: the whole limit is there again.
		var left = reset is { } r && r <= now && limit is not null ? limit : remaining;
		if (left is null)
			return $"limit {Short(limit!.Value)} {what}";
		if (left <= 0)
			exhausted = true;
		else if (limit is > 0 && left < limit / 10)
			low = true;
		return limit is > 0 ? $"{Short(left.Value)}/{Short(limit.Value)} {what}" : $"{Short(left.Value)} {what}";
	}

	static string Label(QuotaFailureKind kind) => kind switch
	{
		QuotaFailureKind.RateLimited => "Rate limited",
		QuotaFailureKind.QuotaExhausted => "Free quota used up",
		QuotaFailureKind.PaymentRequired => "No credits left",
		QuotaFailureKind.Unauthorized => "Key rejected",
		QuotaFailureKind.ModelNotFound => "Not served now",
		QuotaFailureKind.ToolsUnsupported => "Cannot use tools",
		QuotaFailureKind.NoKey => "Needs an API key",
		_ => "Unavailable",
	};

	/// <summary>"in 42 s", "at 14:05", "on 18/11 07:00" (local time).</summary>
	public static string When(DateTimeOffset at, DateTimeOffset now)
	{
		var wait = at - now;
		if (wait < TimeSpan.FromMinutes(1))
			return $"in {Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))} s";
		var local = at.ToLocalTime();
		return local.Date == now.ToLocalTime().Date ? $"at {local:HH:mm}" : $"on {local:dd/MM HH:mm}";
	}

	static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

	static string Ago(DateTimeOffset at, DateTimeOffset now)
	{
		var age = now - at;
		return age < TimeSpan.FromMinutes(1) ? "just now"
			: age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago"
			: age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} h ago"
			: $"{(int)age.TotalDays} d ago";
	}

	static string Unit(QuotaWindow w) => w switch { QuotaWindow.Minute => "min", QuotaWindow.Hour => "h", QuotaWindow.Day => "day", QuotaWindow.Week => "wk", _ => "mo" };

	/// <summary>"950", "14.4K", "1.2M".</summary>
	public static string Short(long n) => n switch
	{
		>= 1_000_000 => (n / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
		>= 10_000 => (n / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "K",
		_ => n.ToString("N0", CultureInfo.InvariantCulture),
	};

	static string Day(DateTimeOffset now) => now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

	// The counters are for one UTC day: a new day starts them again.
	static void Roll(ModelQuotaState s, DateTimeOffset now)
	{
		var today = Day(now);
		if (s.Day == today)
			return;
		s.Day = today;
		s.RequestsToday = 0;
		s.TokensToday = 0;
	}

	void Block(ModelQuotaState s, QuotaFailureKind kind, DateTimeOffset until, string reason)
	{
		s.BlockedKind = kind;
		s.BlockedUntil = until;
		s.BlockedReason = reason;
	}

	void Update(string providerId, string model, Action<ModelQuotaState> change)
	{
		lock (_gate)
		{
			var key = Key(providerId, model);
			if (!_data.Models.TryGetValue(key, out var s))
				_data.Models[key] = s = new ModelQuotaState();
			Roll(s, Now);
			change(s);
			Save();
		}
		Changed?.Invoke();
	}

	static ModelQuotaState Copy(ModelQuotaState s) => new()
	{
		Last = s.Last,
		Day = s.Day,
		RequestsToday = s.RequestsToday,
		TokensToday = s.TokensToday,
		BlockedUntil = s.BlockedUntil,
		BlockedKind = s.BlockedKind,
		BlockedReason = s.BlockedReason,
		NoTools = s.NoTools,
		LastOk = s.LastOk,
	};

	void Load()
	{
		if (_path is null || !File.Exists(_path))
			return;
		try
		{
			var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), Json);
			if (data is not null)
				_data = new Data
				{
					Models = new(data.Models ?? [], StringComparer.Ordinal),
					Providers = new(data.Providers ?? [], StringComparer.Ordinal),
				};
		}
		catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
		{
			// A damaged file only loses the counters.
		}
	}

	// Called under the lock. Written to a temporary file first, so a crash leaves the old one whole.
	void Save()
	{
		if (_path is null)
			return;
		try
		{
			var folder = Path.GetDirectoryName(_path);
			if (!string.IsNullOrEmpty(folder))
				Directory.CreateDirectory(folder);
			var temp = _path + ".tmp";
			File.WriteAllText(temp, JsonSerializer.Serialize(_data, Json));
			File.Move(temp, _path, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}
	}
}
