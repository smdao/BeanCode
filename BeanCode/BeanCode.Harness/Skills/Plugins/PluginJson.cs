using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeanCode.Harness.Skills.Plugins;

/// <summary>Reading and writing the small JSON files of plugins: a file that is not there is empty, a file that is broken says why, and a write never leaves half a file.</summary>
internal static class PluginJson
{
	static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
	static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

	/// <summary>The JSON object in a file. Null with no error when there is no file; null with <paramref name="error"/> when it cannot be read or is not an object.</summary>
	public static JsonObject? ReadObject(string path, out string? error)
	{
		error = null;
		string text;
		try
		{
			if (!File.Exists(path))
				return null;
			text = File.ReadAllText(path);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
		{
			error = e.Message;
			return null;
		}
		return ParseObject(text, out error);
	}

	/// <summary>The JSON object in <paramref name="text"/>, or null with <paramref name="error"/>.</summary>
	public static JsonObject? ParseObject(string text, out string? error)
	{
		error = null;
		if (string.IsNullOrWhiteSpace(text))
			return new JsonObject();
		try
		{
			if (JsonNode.Parse(text, documentOptions: Lenient) is JsonObject value)
				return value;
			error = "the file is not a JSON object";
			return null;
		}
		catch (JsonException e)
		{
			error = e.Message;
			return null;
		}
	}

	/// <summary>Writes <paramref name="node"/> indented, through a temporary file next to it that then takes the file's place.</summary>
	public static void WriteAtomic(string path, JsonNode node)
	{
		var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
		Directory.CreateDirectory(folder);
		var temp = Path.Combine(folder, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
		File.WriteAllText(temp, node.ToJsonString(Indented) + "\n", new UTF8Encoding(false));
		File.Move(temp, path, overwrite: true);
	}

	/// <summary>The string value of a key, or null when it is missing or not a string.</summary>
	public static string? String(JsonObject? obj, string key) =>
		obj is not null && obj.TryGetPropertyValue(key, out var value) && value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

	/// <summary>The boolean value of a key, or null when it is missing or not a boolean.</summary>
	public static bool? Bool(JsonObject? obj, string key) =>
		obj is not null && obj.TryGetPropertyValue(key, out var value) && value is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

	/// <summary>A copy of a node that can be put into another tree.</summary>
	public static JsonNode? Copy(JsonNode? node) => node?.DeepClone();

	/// <summary>The time in Claude Code's format: ISO 8601 in UTC with milliseconds.</summary>
	public static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
