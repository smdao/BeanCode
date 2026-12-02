using System.Text.Json.Nodes;

namespace BeanCode.Cli.Tui;

/// <summary>
/// The folders the user said they trust, kept in one JSON file (<c>~/.beancode/trusted-folders.json</c>). Trusting a folder trusts the folders
/// inside it. The home folder is never saved: trusting it lasts for the session only, because it holds everything else.
/// </summary>
internal sealed class TrustStore(string path)
{
    public bool IsTrusted(string folder)
    {
        var full = Normalize(folder);
        return Load().Any(t => full == t || full.StartsWith(t + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    /// <summary>True when trusting <paramref name="folder"/> cannot be saved (it is the home folder or a folder above it).</summary>
    public static bool IsSessionOnly(string folder)
    {
        var full = Normalize(folder);
        var home = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return full == home || home.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.Ordinal) || full == Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar);
    }

    public void Trust(string folder)
    {
        if (IsSessionOnly(folder))
            return;
        try
        {
            var all = Load();
            var full = Normalize(folder);
            if (all.Contains(full))
                return;
            all.Add(full);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var array = new JsonArray([.. all.Select(f => (JsonNode)f)]);
            File.WriteAllText(path, new JsonObject { ["trustedFolders"] = array }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    List<string> Load()
    {
        try
        {
            if (!File.Exists(path))
                return [];
            var node = JsonNode.Parse(File.ReadAllText(path));
            return node?["trustedFolders"] is JsonArray array
                ? [.. array.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrEmpty(s)).Select(s => Normalize(s!))]
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    static string Normalize(string folder) => Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) is { Length: > 0 } f ? f : Path.DirectorySeparatorChar.ToString();
}
