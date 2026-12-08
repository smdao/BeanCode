using BeanCode.Sdk;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// An AIFunction with a hand-written JSON schema. Apple's schema decoder rejects nullable
/// types such as ["string","null"], so tools declare plain types and optional properties instead
/// of relying on AIFunctionFactory's reflection-generated schema.
/// </summary>
internal sealed class ToolFunction(string name, string description, string schemaJson, Func<ToolArgs, CancellationToken, Task<string>> handler) : AIFunction
{
	readonly JsonElement _schema = AddObjectTitles(name, schemaJson);

	public override string Name => name;

	public override string Description => description;

	public override JsonElement JsonSchema => _schema;

	protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
		await handler(new ToolArgs(arguments), cancellationToken);

	// Essentials.AI names every untitled object schema "Object". Two objects with the same name in
	// one schema (e.g. TodoWrite's arguments and its step items) make Foundation Models fail with
	// GenerativeError 1020000, so every object gets a unique title.
	internal static JsonElement AddObjectTitles(string toolName, string schemaJson)
	{
		var root = JsonNode.Parse(schemaJson)!;
		Visit(root, $"{toolName}_arguments");
		return JsonSerializer.SerializeToElement(root);

		static void Visit(JsonNode? node, string title)
		{
			if (node is not JsonObject obj)
				return;
			// "type" can also be a list (["object","null"]) in schemas MCP servers send.
			if (obj["type"] is JsonValue type && type.TryGetValue<string>(out var kind) && kind == "object" && !obj.ContainsKey("title"))
				obj["title"] = title;
			if (obj["properties"] is JsonObject properties)
			{
				foreach (var (propertyName, property) in properties)
					Visit(property, $"{title}_{propertyName}");
			}
			Visit(obj["items"], $"{title}_item");
		}
	}
}

/// <summary>Thrown for bad arguments; the message is returned to the model as "Error: ...".</summary>

/// <summary>Tolerant accessors over tool arguments, which arrive as JsonElement from both providers.</summary>
internal sealed class ToolArgs
{
	readonly SortedDictionary<string, JsonElement> _values = new(StringComparer.OrdinalIgnoreCase);

	public ToolArgs(IEnumerable<KeyValuePair<string, object?>> arguments)
	{
		foreach (var (key, value) in arguments)
		{
			_values[key] = value is JsonElement element
				? element
				: JsonSerializer.SerializeToElement(value, AIJsonUtilities.DefaultOptions);
		}
	}

	/// <summary>All arguments as a JSON object, for passing on to an MCP server.</summary>
	public JsonObject ToJsonObject()
	{
		var result = new JsonObject();
		foreach (var (key, value) in _values)
			result[key] = JsonNode.Parse(value.GetRawText());
		return result;
	}

	/// <summary>Stable text form of the arguments, used to detect repeated calls.</summary>
	public string Normalized => string.Join("|", _values.Select(kv => $"{kv.Key}={kv.Value.GetRawText()}"));

	/// <summary>Short human-readable form of the arguments for the UI.</summary>
	public string Display => string.Join("\n", _values.Select(kv =>
	{
		var value = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() ?? "" : kv.Value.GetRawText();
		value = value.ReplaceLineEndings(" ");
		return $"{kv.Key}: {(value.Length > 160 ? value[..160] + "…" : value)}";
	}));

	public JsonElement? Element(string name) =>
		_values.TryGetValue(name, out var e) && e.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? e : null;

	public string? String(string name) => Element(name) switch
	{
		null => null,
		{ ValueKind: JsonValueKind.String } e => e.GetString(),
		{ } e => e.GetRawText(),
	};

	public string Required(string name) =>
		String(name) is { } s && !string.IsNullOrWhiteSpace(s) ? s : throw new ToolArgumentException($"'{name}' is required");

	public int Int(string name, int defaultValue, int min, int max)
	{
		var value = Element(name) switch
		{
			{ ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var i) => i,
			{ ValueKind: JsonValueKind.Number } e => (int)Math.Round(e.GetDouble()),
			{ ValueKind: JsonValueKind.String } e when int.TryParse(e.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
			_ => defaultValue,
		};
		return Math.Clamp(value, min, max);
	}

	public bool Bool(string name, bool defaultValue) => Element(name) switch
	{
		{ ValueKind: JsonValueKind.True } => true,
		{ ValueKind: JsonValueKind.False } => false,
		{ ValueKind: JsonValueKind.String } e when bool.TryParse(e.GetString(), out var b) => b,
		_ => defaultValue,
	};

	/// <summary>Reads a string array, also accepting a single string or a JSON-encoded array.</summary>
	public List<string> StringList(string name)
	{
		var element = Element(name);
		if (element is { ValueKind: JsonValueKind.String } s && s.GetString() is { } text)
		{
			if (text.TrimStart().StartsWith('['))
			{
				try
				{
					using var doc = JsonDocument.Parse(text);
					return ReadArray(doc.RootElement);
				}
				catch (JsonException) { }
			}
			return string.IsNullOrWhiteSpace(text) ? [] : [text];
		}
		return element is { ValueKind: JsonValueKind.Array } array ? ReadArray(array) : [];

		static List<string> ReadArray(JsonElement array) =>
			[.. array.EnumerateArray()
				.Select(i => i.ValueKind == JsonValueKind.String ? i.GetString() : i.GetRawText())
				.Where(i => !string.IsNullOrWhiteSpace(i))
				.Select(i => i!.Trim())];
	}
}
