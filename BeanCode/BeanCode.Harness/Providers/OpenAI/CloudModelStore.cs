using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Text.Json;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// The cloud providers the host selected, with their models, and the model in use: one JSON file (<c>cloud-models.json</c>) in the data
/// folder. A missing or damaged file is an empty list with no model chosen. Writes go to a temporary file that is then moved over the
/// old one, so a program closed in the middle keeps the old file whole. Thread-safe.
/// </summary>
internal sealed class CloudModelStore
{
	sealed class Data
	{
		public List<CloudProvider> Providers { get; set; } = [];

		public Choice? Active { get; set; }
	}

	/// <summary>The model in use, by provider id and model id.</summary>
	internal sealed record Choice(string ProviderId, string Model);

	static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

	readonly string? _path;
	readonly object _gate = new();
	Data? _data;

	/// <param name="path">The file; null keeps everything in memory (tests).</param>
	public CloudModelStore(string? path) => _path = path;

	public IReadOnlyList<CloudProvider> Providers
	{
		get
		{
			lock (_gate)
				return [.. Load().Providers];
		}
	}

	public Choice? Active
	{
		get
		{
			lock (_gate)
				return Load().Active;
		}
	}

	public CloudProvider? Find(string providerId)
	{
		lock (_gate)
			return Load().Providers.FirstOrDefault(p => p.Id == providerId);
	}

	/// <summary>Replaces the providers. The model in use is let go when its provider is no longer in the list.</summary>
	/// <returns>True when the model in use was let go.</returns>
	public bool SaveProviders(IEnumerable<CloudProvider> providers)
	{
		lock (_gate)
		{
			var data = Load();
			data.Providers = [.. providers.Where(p => !string.IsNullOrWhiteSpace(p.Id)).DistinctBy(p => p.Id)];
			var dropped = data.Active is { } active && data.Providers.All(p => p.Id != active.ProviderId);
			if (dropped)
				data.Active = null;
			Save(data);
			return dropped;
		}
	}

	/// <summary>Makes a model the one in use; null chooses none.</summary>
	public void SetActive(Choice? choice)
	{
		lock (_gate)
		{
			var data = Load();
			if (data.Active == choice)
				return;
			data.Active = choice;
			Save(data);
		}
	}

	Data Load()
	{
		if (_data is not null)
			return _data;
		try
		{
			if (_path is not null && File.Exists(_path))
			{
				var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), Json) ?? new Data();
				data.Providers = [.. data.Providers.Where(p => p is { Id.Length: > 0, Models: not null })];
				return _data = data;
			}
		}
		catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
		{
			// A damaged file is an empty list; the next save writes a good one.
		}
		return _data = new Data();
	}

	void Save(Data data)
	{
		_data = data;
		if (_path is null)
			return;
		try
		{
			var folder = Path.GetDirectoryName(_path);
			if (!string.IsNullOrEmpty(folder))
				Directory.CreateDirectory(folder);
			var temp = _path + ".tmp";
			File.WriteAllText(temp, JsonSerializer.Serialize(data, Json));
			File.Move(temp, _path, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// Kept in memory; the next save tries the file again.
		}
	}
}
