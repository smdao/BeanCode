using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Json;

/// <summary>
/// The one place JSON options are configured (plan A-18): camelCase names, nulls omitted,
/// string enums that honour <see cref="JsonStringEnumMemberNameAttribute"/>, unknown members ignored.
/// </summary>
public static class HarnessJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
            // Tool arguments parsed by Providers (SafeJson.MaxDepth = 256) must also serialise back; the default is 64.
            MaxDepth = 256,
            // Mirrors JS JSON.stringify for the characters that matter on the wire: keep non-ASCII text readable.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
