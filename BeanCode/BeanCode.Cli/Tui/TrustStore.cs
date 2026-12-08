using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeanCode.Cli.Tui;

/// <summary>
/// The folders the user said they trust, and per-project answers, kept in one JSON file (<c>trusted-folders.json</c> in the BeanCode config folder):
/// <code>{ "trustedFolders": ["/path"], "projects": { "/path": { "hasBeancodeMdExternalIncludesApproved": true, "hasBeancodeMdExternalIncludesWarningShown": true } } }</code>
/// A file with only <c>trustedFolders</c> (older versions) is read as it is. Like Claude Code, trust is inherited from a folder above only up to the root of
/// the git repository that holds the folder (or up to the root of the drive outside a repository). The home folder is never saved: trusting it
/// lasts for the session only, because it holds everything else.
/// </summary>
internal sealed class TrustStore(string path)
{
    const string ApprovedKey = "hasBeancodeMdExternalIncludesApproved";
    const string WarningShownKey = "hasBeancodeMdExternalIncludesWarningShown";

    public string FilePath => path;

    public bool IsTrusted(string folder)
    {
        var trusted = Load();
        if (trusted.Count == 0)
            return false;
        var full = Normalize(folder);
        var boundary = GitRoot(full);
        for (var dir = full; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (trusted.Contains(Normalize(dir)))
                return true;
            if (boundary is not null && Normalize(dir) == boundary)
                return false;
        }
        return false;
    }

    /// <summary>The root of the git repository that holds <paramref name="folder"/>: the nearest folder with a <c>.git</c> folder or file (a worktree or submodule).</summary>
    internal static string? GitRoot(string folder)
    {
        for (var dir = Normalize(folder); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var git = Path.Combine(dir, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return dir;
        }
        return null;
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
        Update(root =>
        {
            var list = root["trustedFolders"] as JsonArray ?? [];
            var full = Normalize(folder);
            if (!list.Any(n => n?.GetValue<string>() is { } s && Normalize(s) == full))
                list.Add(full);
            root["trustedFolders"] = list;
        });
    }

    /// <summary>Whether the person allowed BEANCODE.md imports from outside this project (one answer for the whole project, as in Claude Code).</summary>
    public bool ExternalImportsApproved(string workspace) => Flag(workspace, ApprovedKey);

    /// <summary>Whether the person was already asked about imports from outside this project.</summary>
    public bool ExternalImportsAsked(string workspace) => Flag(workspace, WarningShownKey);

    /// <summary>Saves the answer about imports from outside the project; the question is not asked again either way.</summary>
    public void AnswerExternalImports(string workspace, bool approved) => Update(root =>
    {
        var projects = root["projects"] as JsonObject ?? [];
        var key = Normalize(workspace);
        var project = projects[key] as JsonObject ?? [];
        project[ApprovedKey] = approved;
        project[WarningShownKey] = true;
        projects[key] = project;
        root["projects"] = projects;
    });

    bool Flag(string workspace, string key) =>
        ReadRoot()?["projects"]?[Normalize(workspace)]?[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    void Update(Action<JsonObject> change)
    {
        try
        {
            var root = ReadRoot() ?? [];
            change(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    JsonObject? ReadRoot()
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    HashSet<string> Load()
    {
        try
        {
            return ReadRoot()?["trustedFolders"] is JsonArray array
                ? [.. array.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrEmpty(s)).Select(s => Normalize(s!))]
                : [];
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    static string Normalize(string folder) => Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) is { Length: > 0 } f ? f : Path.DirectorySeparatorChar.ToString();
}
