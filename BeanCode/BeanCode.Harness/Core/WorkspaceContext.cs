using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core;

/// <summary>
/// The directories a session may touch, with symlink-aware containment checks
/// (<c>utils/workspaceContext.ts</c>). Thread-safe.
/// </summary>
public sealed class WorkspaceContext
{
    private static readonly DebugLogger Logger = DebugLogger.Create("WORKSPACE");

    private readonly Lock _gate = new();
    private readonly List<string> _directories = [];
    private readonly List<string> _initialDirectories = [];

    /// <param name="directory">The initial working directory (usually the current directory).</param>
    /// <param name="additionalDirectories">Optional further directories to include.</param>
    public WorkspaceContext(string directory, IEnumerable<string>? additionalDirectories = null)
    {
        AddDirectory(directory);
        // Snapshot only the primary working directory as "initial" (non-removable).
        lock (_gate)
        {
            _initialDirectories.AddRange(_directories);
        }

        foreach (var additional in additionalDirectories ?? [])
        {
            AddDirectory(additional);
        }
    }

    /// <summary>
    /// Adds a directory (relative paths resolve against <paramref name="basePath"/>, default the current
    /// directory). A directory that does not exist or is not a directory is skipped with a debug warning.
    /// </summary>
    public void AddDirectory(string directory, string? basePath = null)
    {
        try
        {
            var resolved = ResolveAndValidateDir(directory, basePath);
            lock (_gate)
            {
                if (!_directories.Contains(resolved, StringComparer.Ordinal))
                {
                    _directories.Add(resolved);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Skipping unreadable directory: {directory} ({e.Message})");
        }
    }

    /// <summary>A copy of all workspace directories (absolute, symlinks resolved).</summary>
    public IReadOnlyList<string> GetDirectories()
    {
        lock (_gate)
        {
            return [.. _directories];
        }
    }

    public IReadOnlyList<string> GetInitialDirectories()
    {
        lock (_gate)
        {
            return [.. _initialDirectories];
        }
    }

    /// <summary>
    /// True when <paramref name="pathToCheck"/> is within any workspace directory once symbolic links are
    /// resolved (trap T-06). A path that does not exist yet is checked at its nearest existing ancestor.
    /// Fails closed: any resolution error means "not within".
    /// </summary>
    public bool IsPathWithinWorkspace(string pathToCheck)
    {
        try
        {
            var resolved = PathUtils.RealpathNearestExisting(pathToCheck);
            foreach (var directory in GetDirectories())
            {
                if (PathUtils.IsPathWithinRoot(resolved, directory))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string ResolveAndValidateDir(string directory, string? basePath)
    {
        var absolute = Path.IsPathRooted(directory)
            ? directory
            : Path.GetFullPath(directory, basePath ?? Directory.GetCurrentDirectory());

        if (File.Exists(absolute))
        {
            throw new IOException($"Path is not a directory: {absolute}");
        }

        if (!Directory.Exists(absolute))
        {
            throw new DirectoryNotFoundException($"Directory does not exist: {absolute}");
        }

        return PathUtils.RealpathNearestExisting(absolute);
    }

    // TODO(port): S-83 WorkspaceContext.onDirectoriesChanged/removeDirectory/setDirectories/resolveRootDirectories and the resolved-path memo cache — skipped because Phase 1 has one fixed workspace and no /directory command
}
