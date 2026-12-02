using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// JSON parsing with the semantics of JavaScript's <c>JSON.parse</c> where they differ from
/// <c>JsonNode.Parse</c> (trap T-16), plus <c>safeJsonParse</c> (<c>utils/safeJsonParse.ts</c>) on top of
/// <see cref="JsonRepair"/>.
/// </summary>
/// <remarks>
/// Pinned on SDK 10.0.404: <c>JsonNode.Parse("{\"a\":1,\"a\":2}")</c> succeeds lazily and the resulting object throws
/// <see cref="ArgumentException"/> as soon as it is enumerated or indexed. JS keeps the <b>last</b> duplicate key, so the
/// document is read through <see cref="JsonDocument"/> and converted here with last-wins semantics. Nesting is capped at
/// <see cref="MaxDepth"/> (deeper input is treated as malformed). A string holding an unpaired surrogate escape is
/// malformed here (JS accepts it); <see cref="JsonRepair"/> then replaces the surrogate with U+FFFD.
/// </remarks>
public static class SafeJson
{
    /// <summary>Maximum container nesting accepted by parse and repair (and by <c>HarnessJson.Options.MaxDepth</c>).</summary>
    public const int MaxDepth = 256;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        MaxDepth = MaxDepth,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    /// <summary>
    /// <c>JSON.parse</c>: strict JSON, the whole text, surrounding whitespace allowed. <paramref name="node"/> is
    /// <c>null</c> for the JSON literal <c>null</c> (which still returns <c>true</c>).
    /// </summary>
    public static bool TryParse(string text, out JsonNode? node) => TryParse(text, out node, out _);

    /// <summary><see cref="TryParse(string, out JsonNode?)"/> that also returns why the text was rejected.</summary>
    public static bool TryParse(string text, out JsonNode? node, out Exception? error)
    {
        node = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(text, DocumentOptions);
            node = Convert(document.RootElement);
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            node = null;
            error = e;
            return false;
        }
    }

    /// <summary>
    /// <c>safeJsonParse</c>: <see cref="TryParse"/>, then <see cref="JsonRepair.TryRepair"/>. Returns <c>false</c> (and
    /// <c>null</c>) when neither works so the caller applies its fallback.
    /// </summary>
    public static bool TryParseOrRepair(string? text, out JsonNode? node)
    {
        node = null;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        return TryParse(text, out node) || JsonRepair.TryRepair(text, out node);
    }

    /// <summary>
    /// Parses <paramref name="text"/> (repairing a truncated tail when needed) and returns an object, or a fresh
    /// empty object when the result is not a JSON object — tool arguments are always objects.
    /// </summary>
    public static JsonObject ParseObjectOrEmpty(string? text) =>
        TryParseOrRepair(text, out var node) && node is JsonObject obj ? obj : new JsonObject();

    private static JsonNode? Convert(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new JsonObject();
                foreach (var property in element.EnumerateObject())
                {
                    obj[property.Name] = Convert(property.Value); // last duplicate wins, like JS
                }

                return obj;
            }

            case JsonValueKind.Array:
            {
                var array = new JsonArray();
                foreach (var item in element.EnumerateArray())
                {
                    array.Add(Convert(item));
                }

                return array;
            }

            case JsonValueKind.String:
                return JsonValue.Create(element.GetString());
            case JsonValueKind.Number:
                return JsonValue.Create(element.Clone());
            case JsonValueKind.True:
                return JsonValue.Create(true);
            case JsonValueKind.False:
                return JsonValue.Create(false);
            default:
                return null;
        }
    }
}
