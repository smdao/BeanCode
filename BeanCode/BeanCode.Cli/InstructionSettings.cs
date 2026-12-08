using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeanCode.Cli;

/// <summary>
/// The instruction-file and auto-memory keys of <c>settings.json</c> (REQ-001), next to the model keys that <c>BeanCodeSettings</c> reads:
/// <code>{ "beancodeMdExcludes": ["**/vendor/BEANCODE.md"], "autoMemoryEnabled": true }</code>
/// A missing or unreadable file gives the defaults: nothing excluded, auto-memory on.
/// </summary>
internal sealed record InstructionSettings(IReadOnlyList<string> Excludes, bool AutoMemoryEnabled)
{
    public const string ExcludesKey = "beancodeMdExcludes";
    public const string AutoMemoryEnabledKey = "autoMemoryEnabled";

    public static InstructionSettings Read(string path)
    {
        var root = ReadRoot(path);
        IReadOnlyList<string> excludes = root?[ExcludesKey] is JsonArray list
            ? [.. list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0)]
            : [];
        var enabled = root?[AutoMemoryEnabledKey] is not JsonValue e || !e.TryGetValue<bool>(out var on) || on;
        return new InstructionSettings(excludes, enabled);
    }

    /// <summary>The interface's colors, Claude Code's <c>theme</c> key: <c>auto</c> (the default), <c>dark</c> or <c>light</c>.</summary>
    public const string ThemeKey = "theme";

    /// <summary>The <c>theme</c> key of the file; null when it has none.</summary>
    public static string? ReadTheme(string path) =>
        ReadRoot(path)?[ThemeKey] is JsonValue v && v.TryGetValue<string>(out var theme) && !string.IsNullOrWhiteSpace(theme) ? theme.Trim() : null;

    /// <summary>Turns auto-memory on or off in the file, keeping every other key. False when the file could not be written.</summary>
    public static bool SetAutoMemory(string path, bool enabled)
    {
        try
        {
            var root = ReadRoot(path) ?? [];
            root[AutoMemoryEnabledKey] = enabled;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static JsonObject? ReadRoot(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
