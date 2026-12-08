using System.Diagnostics;
using System.Globalization;
using System.Text;
using BeanCode.Sdk;

namespace BeanCode.Cli;

/// <summary>One row of <c>/memory</c>: an instruction file, how deep in an import chain it is, and whether it exists yet.</summary>
/// <param name="Loaded">Read for this session; false for a file listed so it can be created or opened, but not read (it is missing, or the folder is not trusted).</param>
internal sealed record MemoryRow(string Label, string Path, bool Exists, int Depth, int Chars, bool Loaded = true);

/// <summary>
/// <c>/memory</c> as in Claude Code (REQ-001, MEM-*): the instruction files of the session, labelled "User instructions" and "Project instructions"
/// (listed even before they exist, so they can be created), the others by name with imports indented under the file that imports them, then auto-memory.
/// The interactive interface shows the rows in a picker and opens the chosen file in an editor; other front ends get <see cref="Text"/>.
/// </summary>
internal static class MemoryCommand
{
    public const string Description = "Edit BEANCODE.md files and memory settings";

    public static IReadOnlyList<MemoryRow> Rows(AgentClient agent, string configFolder, string workspace)
    {
        var user = Path.Combine(configFolder, "BEANCODE.md");
        var project = Path.Combine(workspace, "BEANCODE.md");
        var files = agent.InstructionFiles.Where(f => f.Kind != "AutoMem").ToList();
        var rows = new List<MemoryRow>();
        if (!files.Any(f => f.Path == user))
            rows.Add(new MemoryRow("User instructions", user, File.Exists(user), 0, 0, Loaded: false));
        var depth = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            var d = f.ImportedBy is { } parent && depth.TryGetValue(parent, out var p) ? p + 1 : 0;
            depth[f.Path] = d;
            var label = f.Path == user ? "User instructions"
                : f.Path == project ? "Project instructions"
                : d > 0 ? new string(' ', (d - 1) * 2) + "L " + Path.GetFileName(f.Path)
                : Path.GetFileName(f.Path);
            rows.Add(new MemoryRow(label, f.Path, true, d, f.Chars));
        }
        if (!files.Any(f => f.Path == project))
        {
            var at = rows.FindIndex(r => r.Label == "User instructions") + 1;
            rows.Insert(at, new MemoryRow("Project instructions", project, File.Exists(project), 0, 0, Loaded: false));
        }
        return rows;
    }

    /// <summary>Where a row's file is, as Claude Code says it: "Saved in ~/…" for the person's own file, "Checked in at ./…" for the project's.</summary>
    public static string Where(MemoryRow row, string workspace)
    {
        var shown = Shorten(row.Path, workspace);
        var place = row.Label == "User instructions" ? "Saved in " + shown : row.Label == "Project instructions" ? "Checked in at " + shown : shown;
        if (!row.Exists)
            return place + " · not created yet";
        return row.Loaded ? $"{place} · {row.Chars.ToString("N0", CultureInfo.InvariantCulture)} chars" : place + " · not read in this session (the folder is not trusted)";
    }

    /// <summary>The saved notes of auto-memory (memory.db), oldest first; empty when they cannot be read.</summary>
    public static async Task<IReadOnlyList<MemoryHit>> NotesAsync(AgentClient agent, CancellationToken ct)
    {
        try
        {
            return await agent.Memory.SendAsync(new ListMemories(), ct).ConfigureAwait(false) is MemoryHits hits ? hits.Hits : [];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>The text answer for front ends without a picker (MEM-4).</summary>
    public static async Task<string> TextAsync(AgentClient agent, string configFolder, string workspace, bool autoMemoryOn, bool autoMemorySetting, CancellationToken ct)
    {
        var text = new StringBuilder("Instruction files\n");
        foreach (var row in Rows(agent, configFolder, workspace))
            text.Append("  ").Append(row.Label).Append(" — ").Append(Where(row, workspace)).Append('\n');
        var notes = await NotesAsync(agent, ct).ConfigureAwait(false);
        text.Append('\n').Append(AutoMemoryLine(autoMemoryOn, autoMemorySetting, notes.Count)).Append('\n');
        foreach (var note in notes)
            text.Append("  ").Append(note.Number.ToString(CultureInfo.InvariantCulture)).Append(". ").Append(note.Text).Append('\n');
        foreach (var warning in agent.InstructionWarnings)
            text.Append("Warning: ").Append(warning).Append('\n');
        text.Append("Edit an instruction file with any editor; changes are read at the start of the next session.");
        return text.ToString();
    }

    /// <summary>Whether auto-memory works in this session and how many notes it keeps.</summary>
    public static string AutoMemoryLine(bool on, bool setting, int notes)
    {
        var count = notes == 1 ? "1 note" : notes.ToString(CultureInfo.InvariantCulture) + " notes";
        if (on)
            return $"Auto-memory: on · {count} saved with remember (memory.db)";
        return setting
            ? $"Auto-memory: off for this session (the folder is not trusted, or BEANCODE_DISABLE_AUTO_MEMORY is set) · {count} kept"
            : $"Auto-memory: off · {count} kept";
    }

    static string Shorten(string path, string workspace)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return "./" + Path.GetRelativePath(workspace, path).Replace('\\', '/');
        return home.Length > 0 && path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }
}

/// <summary>The editor <c>/memory</c> opens, chosen as Claude Code does: <c>$VISUAL</c>, else <c>$EDITOR</c>, else the first of <c>code</c>, <c>vi</c>, <c>nano</c> on the PATH.</summary>
internal static class EditorLauncher
{
    static readonly string[] Fallbacks = ["code", "vi", "nano"];

    public static string? Resolve(Func<string, string?> environment)
    {
        if (environment("VISUAL") is { Length: > 0 } visual && visual.Trim().Length > 0)
            return visual.Trim();
        if (environment("EDITOR") is { Length: > 0 } editor && editor.Trim().Length > 0)
            return editor.Trim();
        return Fallbacks.FirstOrDefault(name => OnPath(name, environment("PATH")));
    }

    /// <summary>The program that edits <paramref name="file"/>: the editor command (which may carry its own options) run by the shell, with the file as one argument.</summary>
    public static ProcessStartInfo Command(string editor, string file)
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new ProcessStartInfo("cmd.exe");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add($"{editor} \"{file}\"");
            return psi;
        }
        var sh = new ProcessStartInfo("/bin/sh");
        sh.ArgumentList.Add("-c");
        sh.ArgumentList.Add(editor + " \"$1\"");
        sh.ArgumentList.Add("beancode-editor");
        sh.ArgumentList.Add(file);
        return sh;
    }

    static bool OnPath(string name, string? path)
    {
        foreach (var dir in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? name + ".exe" : name);
            if (File.Exists(candidate))
                return true;
        }
        return false;
    }
}
