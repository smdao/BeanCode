using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// Validates tool arguments against the JSON-schema subset the built-in tools use, with the LLM-friendly coercion of
/// <c>utils/schemaValidator.ts</c> (plan A-04: hand-written instead of Ajv).
/// </summary>
/// <remarks>
/// <para>Supported keywords: <c>type</c> (a string or an array that may include <c>"null"</c>), <c>properties</c>, <c>required</c>,
/// <c>enum</c>, <c>items</c>, <c>minimum</c>/<c>maximum</c>/<c>exclusiveMinimum</c>/<c>exclusiveMaximum</c>, <c>minLength</c>/<c>maxLength</c>,
/// <c>minItems</c>/<c>maxItems</c>, <c>uniqueItems</c>, <c>additionalProperties</c> (<c>false</c> or a schema). Every other keyword
/// is ignored (the JSON-schema spec says to), which includes <c>$ref</c>, <c>anyOf</c>/<c>oneOf</c>/<c>allOf</c>, <c>pattern</c> and
/// <c>format</c> — S-29.</para>
/// <para>Like Ajv without <c>allErrors</c> the first violation is reported, in Ajv's evaluation order: the <c>type</c> check, then
/// <c>enum</c>, then the keywords of the value's type (number, string, array, object — for objects <c>required</c> before
/// <c>additionalProperties</c> before <c>properties</c>). Messages are Ajv's, prefixed like <c>errorsText</c> with
/// <c>dataVar: 'params'</c> and the JSON pointer of the offending value: <c>params must have required property 'x'</c>,
/// <c>params/limit must be integer</c>.</para>
/// <para>When the data does not validate, three coercion passes run over it IN PLACE (so pass a clone you own), in upstream
/// order, and it is validated again: <c>"true"</c>/<c>"false"</c> to booleans, numbers/booleans to strings, numeric strings to
/// numbers — each only where the schema accepts the target type and not the current one. The fourth upstream pass
/// (<c>fixStringifiedJsonValues</c>, JSON text in a string back to an array/object) is S-29.</para>
/// </remarks>
public static partial class ToolSchemaValidator
{
    // TODO(port): S-29 JSON-schema features beyond the subset ($ref, anyOf/oneOf/allOf, draft 2020-12, fixStringifiedJsonValues, strict compile) — skipped because the built-in schemas are plain draft-07 (A-27)

    private const int MaxDepth = 64;

    // JS regex semantics (T-05): ASCII digits, bounded time.
    [GeneratedRegex(@"^-?[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex NumericString();

    /// <summary>Message when the data is not an object (<c>Value of params must be an object</c>).</summary>
    public const string NotAnObjectMessage = "Value of params must be an object";

    /// <summary>
    /// Returns <c>null</c> when <paramref name="data"/> conforms to <paramref name="schema"/> (or there is no schema), else the
    /// message of the first violation. <paramref name="data"/> is mutated by coercion.
    /// </summary>
    public static string? Validate(JsonObject? schema, JsonObject data) => Validate(schema, (JsonNode?)data);

    /// <inheritdoc cref="Validate(JsonObject?, JsonObject)"/>
    public static string? Validate(JsonObject? schema, JsonNode? data)
    {
        if (schema is null)
        {
            return null;
        }

        if (data is not JsonObject root)
        {
            return NotAnObjectMessage;
        }

        var error = ValidateNode(schema, root, string.Empty, 0);
        if (error is null)
        {
            return null;
        }

        // Four-pass coercion upstream; here three (S-29). Order matters (see the upstream comment): booleans first, then
        // strings (which must see the post-pass-1 value so a boolean accepted next to a string is not stringified again),
        // then numbers (which only fires when the schema does NOT accept a string, so it cannot undo pass 2).
        FixBooleanValues(root, schema, 0);
        FixStringValues(root, schema, 0);
        FixNumericValues(root, schema, 0);

        var retried = ValidateNode(schema, root, string.Empty, 0);
        return retried is null ? null : $"params{retried.Value.Path} {retried.Value.Message}";
    }

    // ---- validation -------------------------------------------------------------------------------------------------------

    private readonly record struct SchemaError(string Path, string Message);

    private static SchemaError? ValidateNode(JsonObject schema, JsonNode? data, string path, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        if (schema["type"] is { } typeNode && ReadTypes(typeNode) is { Count: > 0 } types && !types.Any(t => MatchesType(t, data)))
        {
            return new SchemaError(path, "must be " + string.Join(',', types));
        }

        if (schema["enum"] is JsonArray allowed && !allowed.Any(candidate => JsonEquals(candidate, data)))
        {
            return new SchemaError(path, "must be equal to one of the allowed values");
        }

        switch (data)
        {
            case JsonValue value when value.GetValueKind() == JsonValueKind.Number:
                return ValidateNumber(schema, value, path);
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return ValidateString(schema, value.GetValue<string>(), path);
            case JsonArray array:
                return ValidateArray(schema, array, path, depth);
            case JsonObject obj:
                return ValidateObject(schema, obj, path, depth);
            default:
                return null;
        }
    }

    private static List<string>? ReadTypes(JsonNode typeNode)
    {
        if (typeNode is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            return [value.GetValue<string>()];
        }

        if (typeNode is JsonArray array)
        {
            return [.. array.Select(t => t is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : string.Empty).Where(t => t.Length > 0)];
        }

        return null;
    }

    private static bool MatchesType(string type, JsonNode? data) => type switch
    {
        "null" => data is null,
        "boolean" => data is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "string" => data is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "number" => TryGetNumber(data, out _),
        "integer" => TryGetNumber(data, out var d) && d % 1 == 0,
        "array" => data is JsonArray,
        "object" => data is JsonObject,
        _ => true, // an unknown type name never rejects (Ajv would refuse the schema; the lenient path skips validation)
    };

    private static SchemaError? ValidateNumber(JsonObject schema, JsonValue value, string path)
    {
        if (!TryGetNumber(value, out var number))
        {
            return null;
        }

        // Ajv order: maximum, minimum, exclusiveMaximum, exclusiveMinimum, multipleOf.
        if (TryGetLimit(schema, "maximum", out var maximum) && number > maximum)
        {
            return new SchemaError(path, "must be <= " + LimitText(schema, "maximum"));
        }

        if (TryGetLimit(schema, "minimum", out var minimum) && number < minimum)
        {
            return new SchemaError(path, "must be >= " + LimitText(schema, "minimum"));
        }

        if (TryGetLimit(schema, "exclusiveMaximum", out var exclusiveMaximum) && number >= exclusiveMaximum)
        {
            return new SchemaError(path, "must be < " + LimitText(schema, "exclusiveMaximum"));
        }

        if (TryGetLimit(schema, "exclusiveMinimum", out var exclusiveMinimum) && number <= exclusiveMinimum)
        {
            return new SchemaError(path, "must be > " + LimitText(schema, "exclusiveMinimum"));
        }

        return null;
    }

    private static SchemaError? ValidateString(JsonObject schema, string text, string path)
    {
        var hasMax = TryGetLimit(schema, "maxLength", out var maxLength);
        var hasMin = TryGetLimit(schema, "minLength", out var minLength);
        if (!hasMax && !hasMin)
        {
            return null;
        }

        // Ajv counts Unicode code points (its `unicode` option), not UTF-16 units.
        var length = CodePointLength(text);
        if (hasMax && length > maxLength)
        {
            return new SchemaError(path, $"must NOT have more than {LimitText(schema, "maxLength")} characters");
        }

        if (hasMin && length < minLength)
        {
            return new SchemaError(path, $"must NOT have fewer than {LimitText(schema, "minLength")} characters");
        }

        return null;
    }

    private static SchemaError? ValidateArray(JsonObject schema, JsonArray array, string path, int depth)
    {
        if (TryGetLimit(schema, "maxItems", out var maxItems) && array.Count > maxItems)
        {
            return new SchemaError(path, $"must NOT have more than {LimitText(schema, "maxItems")} items");
        }

        if (TryGetLimit(schema, "minItems", out var minItems) && array.Count < minItems)
        {
            return new SchemaError(path, $"must NOT have fewer than {LimitText(schema, "minItems")} items");
        }

        if (schema["uniqueItems"] is JsonValue unique && unique.GetValueKind() == JsonValueKind.True)
        {
            // Ajv scans from the end: the highest index with an earlier twin, paired with the nearest earlier twin.
            for (var i = array.Count - 1; i >= 1; i--)
            {
                for (var j = i - 1; j >= 0; j--)
                {
                    if (JsonEquals(array[i], array[j]))
                    {
                        return new SchemaError(path, $"must NOT have duplicate items (items ## {j} and {i} are identical)");
                    }
                }
            }
        }

        if (schema["items"] is JsonObject itemSchema)
        {
            for (var i = 0; i < array.Count; i++)
            {
                var error = ValidateNode(itemSchema, array[i], $"{path}/{i}", depth + 1);
                if (error is not null)
                {
                    return error;
                }
            }
        }

        return null;
    }

    private static SchemaError? ValidateObject(JsonObject schema, JsonObject data, string path, int depth)
    {
        if (TryGetLimit(schema, "maxProperties", out var maxProperties) && data.Count > maxProperties)
        {
            return new SchemaError(path, $"must NOT have more than {LimitText(schema, "maxProperties")} properties");
        }

        if (TryGetLimit(schema, "minProperties", out var minProperties) && data.Count < minProperties)
        {
            return new SchemaError(path, $"must NOT have fewer than {LimitText(schema, "minProperties")} properties");
        }

        if (schema["required"] is JsonArray required)
        {
            foreach (var name in required)
            {
                if (name is JsonValue v && v.GetValueKind() == JsonValueKind.String && !data.ContainsKey(v.GetValue<string>()))
                {
                    return new SchemaError(path, $"must have required property '{v.GetValue<string>()}'");
                }
            }
        }

        var properties = schema["properties"] as JsonObject;
        var additional = schema["additionalProperties"];
        if (additional is JsonValue flag && flag.GetValueKind() == JsonValueKind.False)
        {
            foreach (var key in data.Select(p => p.Key))
            {
                if (properties is null || !properties.ContainsKey(key))
                {
                    return new SchemaError(path, "must NOT have additional properties");
                }
            }
        }

        if (properties is not null)
        {
            foreach (var (key, propertySchema) in properties)
            {
                if (propertySchema is JsonObject child && data.TryGetPropertyValue(key, out var value))
                {
                    var error = ValidateNode(child, value, $"{path}/{EscapePointer(key)}", depth + 1);
                    if (error is not null)
                    {
                        return error;
                    }
                }
            }
        }

        if (additional is JsonObject additionalSchema)
        {
            foreach (var (key, value) in data)
            {
                if (properties is null || !properties.ContainsKey(key))
                {
                    var error = ValidateNode(additionalSchema, value, $"{path}/{EscapePointer(key)}", depth + 1);
                    if (error is not null)
                    {
                        return error;
                    }
                }
            }
        }

        return null;
    }

    private static string EscapePointer(string key) => key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static int CodePointLength(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    private static bool TryGetNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue json || json.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        return double.TryParse(json.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private static bool TryGetLimit(JsonObject schema, string keyword, out double limit)
    {
        limit = 0;
        return schema[keyword] is JsonNode node && TryGetNumber(node, out limit);
    }

    private static string LimitText(JsonObject schema, string keyword) => schema[keyword]!.ToJsonString();

    /// <summary>JSON equality as Ajv's <c>equal</c>: numbers by value, objects regardless of key order.</summary>
    private static bool JsonEquals(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        switch (a)
        {
            case JsonArray left when b is JsonArray right:
                return left.Count == right.Count && left.Zip(right).All(pair => JsonEquals(pair.First, pair.Second));
            case JsonObject left when b is JsonObject right:
                return left.Count == right.Count && left.All(pair => right.TryGetPropertyValue(pair.Key, out var other) && JsonEquals(pair.Value, other));
            case JsonValue left when b is JsonValue right:
                var kind = left.GetValueKind();
                if (kind != right.GetValueKind() && !(kind is JsonValueKind.True or JsonValueKind.False && right.GetValueKind() is JsonValueKind.True or JsonValueKind.False))
                {
                    return false;
                }

                return kind switch
                {
                    JsonValueKind.Number => TryGetNumber(left, out var x) && TryGetNumber(right, out var y) && x == y,
                    JsonValueKind.String => string.Equals(left.GetValue<string>(), right.GetValue<string>(), StringComparison.Ordinal),
                    _ => kind == right.GetValueKind(),
                };
            default:
                return false;
        }
    }

    // ---- coercion ---------------------------------------------------------------------------------------------------------

    /// <summary>The JSON-schema types a property accepts (<c>getAcceptedTypes</c>, reduced to <c>type</c>; composition keywords are S-29).</summary>
    private static HashSet<string>? AcceptedTypes(JsonObject schema)
    {
        var types = schema["type"] is { } node ? ReadTypes(node) : null;
        return types is { Count: > 0 } ? [.. types] : null;
    }

    /// <summary>The closest JSON-schema type name of a value (<c>valueToSchemaType</c>); <c>null</c> for non-finite numbers.</summary>
    private static string? ValueToSchemaType(JsonNode? value)
    {
        switch (value)
        {
            case null:
                return "null";
            case JsonArray:
                return "array";
            case JsonObject:
                return "object";
            case JsonValue json:
                switch (json.GetValueKind())
                {
                    case JsonValueKind.True or JsonValueKind.False:
                        return "boolean";
                    case JsonValueKind.String:
                        return "string";
                    case JsonValueKind.Number:
                        return TryGetNumber(json, out var d) ? (d % 1 == 0 ? "integer" : "number") : null;
                }

                return null;
            default:
                return null;
        }
    }

    /// <summary><c>typeIsAccepted</c>: <c>integer</c> is a subtype of <c>number</c>.</summary>
    private static bool TypeIsAccepted(string valueType, HashSet<string> accepted) =>
        accepted.Contains(valueType) || (valueType == "integer" && accepted.Contains("number"));

    private static bool SchemaHasObjectShape(JsonObject schema) =>
        schema["properties"] is not null
        || (schema["additionalProperties"] is { } additional && !(additional is JsonValue v && v.GetValueKind() == JsonValueKind.False));

    private static JsonObject? PropertySchema(JsonObject schema, string key)
    {
        if ((schema["properties"] as JsonObject)?[key] is JsonObject declared)
        {
            return declared;
        }

        return schema["additionalProperties"] as JsonObject;
    }

    /// <summary>Pass 1 (<c>fixBooleanValues</c>): <c>"true"</c>/<c>"false"</c> become booleans where the schema accepts boolean and not string.</summary>
    private static void FixBooleanValues(JsonObject data, JsonObject schema, int depth)
    {
        if (depth > MaxDepth || !SchemaHasObjectShape(schema))
        {
            return;
        }

        foreach (var key in data.Select(p => p.Key).ToList())
        {
            var value = data[key];
            var resolved = PropertySchema(schema, key);

            switch (value)
            {
                case JsonArray array:
                    if (resolved?["items"] is JsonObject items)
                    {
                        if (SchemaHasObjectShape(items))
                        {
                            foreach (var item in array.OfType<JsonObject>())
                            {
                                FixBooleanValues(item, items, depth + 1);
                            }
                        }
                        else if (AcceptedTypes(items) is { } itemsAccepted && itemsAccepted.Contains("boolean") && !itemsAccepted.Contains("string"))
                        {
                            for (var i = 0; i < array.Count; i++)
                            {
                                if (BooleanText(array[i]) is { } boolean)
                                {
                                    array[i] = JsonValue.Create(boolean);
                                }
                            }
                        }
                    }

                    break;
                case JsonObject obj:
                    if (resolved is not null && SchemaHasObjectShape(resolved))
                    {
                        FixBooleanValues(obj, resolved, depth + 1);
                    }

                    break;
                default:
                    if (BooleanText(value) is { } coerced
                        && resolved is not null
                        && AcceptedTypes(resolved) is { } accepted
                        && accepted.Contains("boolean")
                        && !accepted.Contains("string"))
                    {
                        data[key] = JsonValue.Create(coerced);
                    }

                    break;
            }
        }
    }

    private static bool? BooleanText(JsonNode? node)
    {
        if (node is not JsonValue json || json.GetValueKind() != JsonValueKind.String)
        {
            return null;
        }

        var lower = json.GetValue<string>().ToLowerInvariant();
        return lower switch { "true" => true, "false" => false, _ => null };
    }

    /// <summary>Pass 2 (<c>fixStringValues</c>): numbers and booleans become strings where the schema accepts string and not the current type.</summary>
    private static void FixStringValues(JsonObject data, JsonObject schema, int depth)
    {
        if (depth > MaxDepth || !SchemaHasObjectShape(schema))
        {
            return;
        }

        foreach (var key in data.Select(p => p.Key).ToList())
        {
            var value = data[key];
            if (PropertySchema(schema, key) is not { } resolved)
            {
                continue;
            }

            switch (value)
            {
                case JsonArray array:
                    if (resolved["items"] is JsonObject items)
                    {
                        if (SchemaHasObjectShape(items))
                        {
                            foreach (var item in array.OfType<JsonObject>())
                            {
                                FixStringValues(item, items, depth + 1);
                            }
                        }
                        else if (AcceptedTypes(items) is { } itemsAccepted && itemsAccepted.Contains("string"))
                        {
                            for (var i = 0; i < array.Count; i++)
                            {
                                if (StringifyScalar(array[i], itemsAccepted) is { } text)
                                {
                                    array[i] = JsonValue.Create(text);
                                }
                            }
                        }
                    }

                    break;
                case JsonObject obj:
                    if (SchemaHasObjectShape(resolved))
                    {
                        FixStringValues(obj, resolved, depth + 1);
                    }

                    break;
                default:
                    if (AcceptedTypes(resolved) is { } accepted && accepted.Contains("string") && StringifyScalar(value, accepted) is { } stringified)
                    {
                        data[key] = JsonValue.Create(stringified);
                    }

                    break;
            }
        }
    }

    /// <summary>The string form of a number or boolean whose type the schema does not accept; <c>null</c> when it should stay as it is.</summary>
    private static string? StringifyScalar(JsonNode? value, HashSet<string> accepted)
    {
        if (value is not JsonValue json || json.GetValueKind() is not (JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
        {
            return null;
        }

        var currentType = ValueToSchemaType(value);
        if (currentType is null || TypeIsAccepted(currentType, accepted))
        {
            return null;
        }

        return json.GetValueKind() switch
        {
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => JsNumberText(json),
        };
    }

    /// <summary>JS <c>String(number)</c> for the numbers a model writes: integers without a decimal point, otherwise the shortest round trip.</summary>
    private static string JsNumberText(JsonValue number)
    {
        if (!TryGetNumber(number, out var d))
        {
            return number.ToJsonString();
        }

        if (d % 1 == 0 && Math.Abs(d) < 1e21)
        {
            return d.ToString("0", CultureInfo.InvariantCulture);
        }

        return d.ToString("R", CultureInfo.InvariantCulture).Replace("E+", "e+", StringComparison.Ordinal).Replace("E-", "e-", StringComparison.Ordinal);
    }

    /// <summary>Pass 3 (<c>fixNumericValues</c>): numeric strings become numbers where the schema accepts integer/number and not string.</summary>
    private static void FixNumericValues(JsonNode data, JsonObject schema, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        var properties = schema["properties"] as JsonObject;
        var items = schema["items"] as JsonObject;

        void Visit(string keyOrIndex, JsonNode? value, Action<JsonNode> assign)
        {
            var childSchema = data is JsonArray ? items : properties?[keyOrIndex] as JsonObject;
            switch (value)
            {
                case JsonObject or JsonArray:
                    FixNumericValues(value, childSchema ?? [], depth + 1);
                    return;
                case JsonValue json when json.GetValueKind() == JsonValueKind.String:
                    break;
                default:
                    return;
            }

            var accepted = childSchema is null ? null : AcceptedTypes(childSchema);
            if (accepted is null || accepted.Contains("string"))
            {
                return;
            }

            var wantsInteger = accepted.Contains("integer");
            var wantsNumber = accepted.Contains("number");
            if (!wantsInteger && !wantsNumber)
            {
                return;
            }

            var trimmed = JsCompat.Trim(((JsonValue)value!).GetValue<string>());
            try
            {
                if (!NumericString().IsMatch(trimmed))
                {
                    return;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return;
            }

            if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            {
                return;
            }

            if (wantsInteger && !wantsNumber && number % 1 != 0)
            {
                return;
            }

            // parseFloat for number, parseInt (the integer part) for integer.
            var parsed = wantsNumber ? number : Math.Truncate(number);
            assign(NumberNode(parsed));
        }

        switch (data)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    Visit(key, obj[key], replacement => obj[key] = replacement);
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var index = i;
                    Visit(index.ToString(CultureInfo.InvariantCulture), array[index], replacement => array[index] = replacement);
                }

                break;
        }
    }

    /// <summary>
    /// A number node that converts to any numeric type like a freshly parsed one (a node made with <c>JsonValue.Create(long)</c> would
    /// refuse <c>GetValue&lt;int&gt;()</c> in the tool that reads the coerced argument).
    /// </summary>
    private static JsonNode NumberNode(double value) =>
        JsonNode.Parse(value % 1 == 0 && Math.Abs(value) < 1e21
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("R", CultureInfo.InvariantCulture))!;

    /// <summary>Exposes the first-violation message of <see cref="Validate(JsonObject?, JsonNode?)"/> without coercion (for tests of the validator itself).</summary>
    internal static string? ValidateWithoutCoercion(JsonObject schema, JsonNode? data)
    {
        var error = ValidateNode(schema, data, string.Empty, 0);
        return error is null ? null : $"params{error.Value.Path} {error.Value.Message}";
    }
}
