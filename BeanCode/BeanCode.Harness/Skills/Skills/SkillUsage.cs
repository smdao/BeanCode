using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeanCode.Sdk;

/// <summary>
/// How often each skill was started and when last, kept in <c>skill-usage.json</c> of the person's BeanCode folder (like Claude Code's
/// <c>skillUsage</c>). When the model's list of skills does not fit, the skills used most, recently, keep their descriptions.
/// Without a file it counts in memory only. A file that cannot be read or written is ignored.
/// </summary>
internal sealed class SkillUsage(string? file)
{
	static readonly TimeSpan WriteEvery = TimeSpan.FromMinutes(1);

	readonly object _gate = new();
	Dictionary<string, (int Count, DateTimeOffset Last)>? _counts;
	readonly Dictionary<string, DateTimeOffset> _written = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>Counts one use of the skill now.</summary>
	public void Record(string name) => Record(name, DateTimeOffset.UtcNow);

	internal void Record(string name, DateTimeOffset now)
	{
		lock (_gate)
		{
			var counts = Counts();
			var (count, _) = counts.GetValueOrDefault(name);
			counts[name] = (count + 1, now);
			// Written at most once a minute for each skill, as Claude Code does, so a skill run in a loop does not write the file every time.
			if (file is null || (_written.TryGetValue(name, out var last) && now - last < WriteEvery))
				return;
			_written[name] = now;
			try
			{
				var json = new JsonObject();
				foreach (var (key, (n, at)) in counts)
					json[key] = new JsonObject { ["usageCount"] = n, ["lastUsedAt"] = at.ToUnixTimeMilliseconds() };
				Directory.CreateDirectory(Path.GetDirectoryName(file)!);
				var temp = file + ".tmp";
				File.WriteAllText(temp, json.ToJsonString());
				File.Move(temp, file, overwrite: true);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
			}
		}
	}

	/// <summary>How many times the skill was started and when last; null when never.</summary>
	public (int Count, DateTimeOffset Last)? Get(string name)
	{
		lock (_gate)
			return Counts().TryGetValue(name, out var usage) && usage.Count > 0 ? usage : null;
	}

	// skill-tokens.json: { "NAME": { "yyyy-MM-dd": tokens } }, the days of the last week only.
	string? TokensFile => file is null ? null : Path.Combine(Path.GetDirectoryName(file)!, "skill-tokens.json");
	readonly Dictionary<string, Dictionary<string, long>> _tokens = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>Adds the tokens of a prompt the skill ran in (input and output of its model calls), to the day they were spent.</summary>
	public void AddTokens(string name, long tokens) => AddTokens(name, tokens, DateTimeOffset.UtcNow);

	internal void AddTokens(string name, long tokens, DateTimeOffset now)
	{
		if (tokens <= 0)
			return;
		lock (_gate)
		{
			var all = ReadTokens();
			if (!all.TryGetValue(name, out var days))
				all[name] = days = new Dictionary<string, long>(StringComparer.Ordinal);
			var day = now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
			days[day] = days.GetValueOrDefault(day) + tokens;
			var oldest = now.UtcDateTime.Date.AddDays(-8).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
			var json = new JsonObject();
			foreach (var (skill, byDay) in all)
			{
				foreach (var old in byDay.Keys.Where(d => string.CompareOrdinal(d, oldest) < 0).ToList())
					byDay.Remove(old);
				if (byDay.Count > 0)
					json[skill] = new JsonObject([.. byDay.Select(d => new KeyValuePair<string, JsonNode?>(d.Key, d.Value))]);
			}
			if (TokensFile is not { } tokensFile)
				return;
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(tokensFile)!);
				var temp = tokensFile + ".tmp";
				File.WriteAllText(temp, json.ToJsonString());
				File.Move(temp, tokensFile, overwrite: true);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
			}
		}
	}

	/// <summary>The tokens of the prompts the skill ran in over the last 7 days; null when there were none.</summary>
	public long? WeekTokens(string name) => WeekTokens(name, DateTimeOffset.UtcNow);

	internal long? WeekTokens(string name, DateTimeOffset now)
	{
		lock (_gate)
		{
			if (!ReadTokens().TryGetValue(name, out var days))
				return null;
			var first = now.UtcDateTime.Date.AddDays(-6).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
			var sum = days.Where(d => string.CompareOrdinal(d.Key, first) >= 0).Sum(d => d.Value);
			return sum > 0 ? sum : null;
		}
	}

	/// <summary>The kept token counts: the file (read again each time, so other sessions' counts are seen) or, without one, what this process counted.</summary>
	Dictionary<string, Dictionary<string, long>> ReadTokens()
	{
		if (TokensFile is not { } tokensFile)
			return _tokens;
		var all = new Dictionary<string, Dictionary<string, long>>(StringComparer.OrdinalIgnoreCase);
		try
		{
			if (File.Exists(tokensFile) && JsonNode.Parse(File.ReadAllText(tokensFile)) is JsonObject json)
				foreach (var (skill, value) in json)
					if (value is JsonObject byDay)
						all[skill] = byDay.Where(d => d.Value is JsonValue v && v.TryGetValue<long>(out _)).ToDictionary(d => d.Key, d => d.Value!.GetValue<long>(), StringComparer.Ordinal);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
		{
		}
		return all;
	}

	/// <summary>The skill's score, as Claude Code computes it: uses × max(0.5^(days since last use / 7), 0.1); 0 when never used.</summary>
	public double Score(string name) => Score(name, DateTimeOffset.UtcNow);

	internal double Score(string name, DateTimeOffset now)
	{
		lock (_gate)
		{
			if (!Counts().TryGetValue(name, out var usage) || usage.Count == 0)
				return 0;
			var days = Math.Max(0, (now - usage.Last).TotalDays);
			return usage.Count * Math.Max(Math.Pow(0.5, days / 7), 0.1);
		}
	}

	Dictionary<string, (int Count, DateTimeOffset Last)> Counts()
	{
		if (_counts is not null)
			return _counts;
		_counts = new(StringComparer.OrdinalIgnoreCase);
		try
		{
			if (file is not null && File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject json)
				foreach (var (key, value) in json)
					if (value is JsonObject entry && entry["usageCount"]?.GetValue<int>() is int count && entry["lastUsedAt"]?.GetValue<long>() is long at)
						_counts[key] = (count, DateTimeOffset.FromUnixTimeMilliseconds(at));
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
		{
		}
		return _counts;
	}
}
