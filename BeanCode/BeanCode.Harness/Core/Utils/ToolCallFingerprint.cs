using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Utils;

/// <summary>
/// Stable identity of a (tool, args) call for repeat tracking (<c>tools/tool-call-repeat-key.ts</c>): a SHA-256
/// over the canonicalised name and args (legacy aliases resolved, object keys sorted, array order preserved,
/// numbers normalised so <c>1.0</c> equals <c>1</c>), so identical calls that differ only in field order, in a
/// legacy alias such as <c>task</c> vs <c>agent</c>, or in number spelling hash to the same key, and large
/// payloads are retained as a fixed-size digest. Fingerprints only need to be self-consistent: no byte parity
/// with upstream's <c>JSON.stringify</c> is attempted.
/// </summary>
public static class ToolCallFingerprint
{
    public static string GetToolCallRepeatKey(string toolName, JsonNode? args)
    {
        var builder = new StringBuilder();
        builder.Append(ToolNames.CanonicalToolName(toolName)).Append(':');
        AppendCanonical(builder, args ?? new JsonObject());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void AppendCanonical(StringBuilder builder, JsonNode? node)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case JsonObject obj:
                builder.Append('{');
                var first = true;
                // Ordinal = UTF-16 code unit order, like JS Array.prototype.sort() on keys.
                foreach (var key in obj.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    builder.Append(JsonSerializer.Serialize(key)).Append(':');
                    AppendCanonical(builder, obj[key]);
                }

                builder.Append('}');
                break;
            case JsonArray array:
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    AppendCanonical(builder, array[i]);
                }

                builder.Append(']');
                break;
            case JsonValue value:
                AppendValue(builder, value);
                break;
        }
    }

    private static void AppendValue(StringBuilder builder, JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                builder.Append(JsonSerializer.Serialize(value.GetValue<string>()));
                break;
            case JsonValueKind.Number:
                // JS numbers are doubles: normalise through double so 1.0 and 1 (and 1e0) agree. The textual form is
                // used because GetValue<double>() throws for a CLR-backed int/long value.
                builder.Append(double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)
                    .ToString("R", CultureInfo.InvariantCulture));
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            default:
                builder.Append("null");
                break;
        }
    }
}
