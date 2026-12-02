namespace BeanCode.Cli.Tui;

/// <summary>The workspace's files for @ suggestions, listed once in the background (skipping build output and dependency folders).</summary>
internal sealed class FileIndex
{
    static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "build", "out", ".next", "target", "__pycache__", ".venv", "venv", ".gradle", "Pods", "DerivedData",
    };

    const int MaxFiles = 30_000;
    readonly string _root;
    Task<List<string>>? _files;

    public FileIndex(string root) => _root = root;

    public void Warm() => _files ??= Task.Run(List);

    List<string> List()
    {
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(_root);
        while (pending.Count > 0 && files.Count < MaxFiles)
        {
            var dir = pending.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (!Skip.Contains(name) && (File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(sub);
                }
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    files.Add(Path.GetRelativePath(_root, file).Replace('\\', '/'));
                    if (files.Count >= MaxFiles)
                        break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    /// <summary>Up to <paramref name="max"/> paths matching <paramref name="query"/>: file names that start with it first, then paths that contain it.</summary>
    public IReadOnlyList<string> Find(string query, int max = 8)
    {
        Warm();
        if (_files is not { IsCompletedSuccessfully: true })
            return [];
        var files = _files.Result;
        if (query.Length == 0)
            return files.Where(f => !f.Contains('/')).Take(max).ToList();
        return files
            .Select(f => (Path: f, Rank: Rank(f, query)))
            .Where(x => x.Rank >= 0)
            .OrderBy(x => x.Rank).ThenBy(x => x.Path.Length)
            .Take(max)
            .Select(x => x.Path)
            .ToList();
    }

    static int Rank(string path, string query)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (path.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 1;
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 2;
        if (path.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 3;
        return -1;
    }
}
