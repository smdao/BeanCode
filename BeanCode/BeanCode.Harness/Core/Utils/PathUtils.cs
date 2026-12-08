namespace BeanCode.Harness.Core.Utils;

/// <summary>
/// Path helpers shared by the workspace checks, the tools and the permission rules
/// (<c>utils/workspaceContext.ts:291-367</c>, <c>utils/paths.ts</c>): the symlink-aware resolution that every containment
/// check needs (WP1), and the display/escape/resolve helpers the tools use (WP6a).
/// </summary>
public static class PathUtils
{
    private const int MaxSymlinkHops = 40;

    /// <summary>The characters that need a backslash in a shell word (<c>SHELL_SPECIAL_CHARS</c>, <c>utils/paths.ts:47</c>).</summary>
    public const string ShellSpecialChars = " \t()[]{};|*?$`'\"#&<>!~,";

    /// <summary>The parameter names that carry a file path across the file tools (<c>PATH_ARG_KEYS</c>).</summary>
    public static IReadOnlyList<string> PathArgKeys { get; } = ["file_path", "path", "filePath", "notebook_path"];

    /// <summary>
    /// Resolves <paramref name="path"/> the way <c>fs.realpath</c> does, but tolerates a missing tail
    /// (<c>RealpathNearestExisting</c>, trap T-06): symbolic links are resolved component by component for the
    /// longest existing prefix (a <c>..</c> after a link follows the link target, never the lexical parent), and
    /// the components that do not exist yet are appended unchanged. The result is therefore the canonical
    /// destination a write to <paramref name="path"/> would hit.
    /// </summary>
    /// <exception cref="IOException">A symbolic link cycle (more than 40 hops).</exception>
    public static string RealpathNearestExisting(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var start = Path.IsPathRooted(path) ? path : Path.Combine(Directory.GetCurrentDirectory(), path);
        var root = Path.GetPathRoot(start)!;
        var pending = new LinkedList<string>(SplitSegments(start[root.Length..]));
        var resolved = root;
        var missingTail = new List<string>();
        var hops = 0;

        while (pending.First is { } head)
        {
            var segment = head.Value;
            pending.RemoveFirst();
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (missingTail.Count > 0)
            {
                // Below a component that does not exist: nothing left to resolve, only normalise.
                if (segment == "..")
                {
                    missingTail.RemoveAt(missingTail.Count - 1);
                }
                else
                {
                    missingTail.Add(segment);
                }

                continue;
            }

            if (segment == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? root;
                continue;
            }

            var candidate = Path.Combine(resolved, segment);
            var linkTarget = TryReadLink(candidate);
            if (linkTarget is not null)
            {
                if (++hops > MaxSymlinkHops)
                {
                    throw new IOException($"Too many levels of symbolic links: {path}");
                }

                var targetRooted = Path.IsPathRooted(linkTarget);
                var targetRoot = targetRooted ? Path.GetPathRoot(linkTarget)! : string.Empty;
                var targetSegments = SplitSegments(linkTarget[targetRoot.Length..]);
                for (var i = targetSegments.Count - 1; i >= 0; i--)
                {
                    pending.AddFirst(targetSegments[i]);
                }

                if (targetRooted)
                {
                    resolved = targetRoot;
                }

                continue;
            }

            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                resolved = candidate;
            }
            else
            {
                missingTail.Add(segment);
            }
        }

        return missingTail.Count == 0 ? resolved : Path.Combine([resolved, .. missingTail]);
    }

    /// <summary>
    /// True when <paramref name="pathToCheck"/> is <paramref name="rootDirectory"/> or below it
    /// (<c>isPathWithinRoot</c>); a purely lexical check, so resolve both sides first.
    /// </summary>
    public static bool IsPathWithinRoot(string pathToCheck, string rootDirectory)
    {
        var relative = Path.GetRelativePath(rootDirectory, pathToCheck);
        return !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && relative != ".."
            && !Path.IsPathRooted(relative);
    }

    /// <summary>
    /// <c>isSubpath</c>: <paramref name="childPath"/> is <paramref name="parentPath"/> or below it. A purely lexical check;
    /// resolve both sides first (see <see cref="RealpathNearestExisting"/>).
    /// </summary>
    public static bool IsSubpath(string parentPath, string childPath) => IsPathWithinRoot(childPath, parentPath);

    /// <summary><c>isSubpaths</c>: below any of <paramref name="parentPaths"/>.</summary>
    public static bool IsSubpaths(IEnumerable<string> parentPaths, string childPath) => parentPaths.Any(parent => IsSubpath(parent, childPath));

    /// <summary>
    /// <c>makeRelative</c>: the path of <paramref name="targetPath"/> relative to <paramref name="rootDirectory"/> (<c>.</c> for
    /// the root itself); a target outside the root comes back as its absolute resolved path.
    /// </summary>
    public static string MakeRelative(string targetPath, string rootDirectory)
    {
        var resolvedTarget = Path.GetFullPath(targetPath);
        var resolvedRoot = Path.GetFullPath(rootDirectory);
        if (!IsSubpath(resolvedRoot, resolvedTarget))
        {
            return resolvedTarget;
        }

        var relative = Path.GetRelativePath(resolvedRoot, resolvedTarget);
        return relative.Length == 0 ? "." : relative;
    }

    /// <summary>
    /// <c>shortenPath</c>: shortens a path longer than <paramref name="maxLen"/> to root + first segment + <c>...</c> + the
    /// trailing segments that fit, e.g. <c>/path/.../long/file.txt</c>.
    /// </summary>
    public static string ShortenPath(string filePath, int maxLen = 80)
    {
        if (filePath.Length <= maxLen)
        {
            return filePath;
        }

        const string ellipsis = "...";
        var separator = Path.DirectorySeparatorChar.ToString();
        if (maxLen < 10)
        {
            return filePath[..Math.Max(0, maxLen - 3)] + ellipsis;
        }

        var root = Path.GetPathRoot(filePath) ?? string.Empty;
        var relativePath = filePath[root.Length..];
        var segments = relativePath.Split(Path.DirectorySeparatorChar).Where(segment => segment.Length > 0).ToList();

        if (segments.Count == 0)
        {
            return root.Length <= maxLen ? root : root[..(maxLen - 3)] + ellipsis;
        }

        if (segments.Count == 1)
        {
            var full = root + segments[0];
            if (full.Length <= maxLen)
            {
                return full;
            }

            var keep = (maxLen - 3) / 2;
            return full[..keep] + ellipsis + full[^keep..];
        }

        // 2+ segments: always keep the root and the first segment, then add segments from the end while they fit.
        var startPart = root + segments[0];
        var endSegments = new List<string>();
        for (var i = segments.Count - 1; i >= 1; i--)
        {
            var endPart = string.Join(separator, endSegments.Prepend(segments[i]));
            var needsEllipsis = i > 1;
            var candidate = needsEllipsis ? startPart + separator + ellipsis + separator + endPart : startPart + separator + endPart;
            if (candidate.Length > maxLen)
            {
                break;
            }

            endSegments.Insert(0, segments[i]);
            if (i == 1)
            {
                return candidate;
            }
        }

        if (endSegments.Count == 0)
        {
            var keep = (maxLen - 3) / 2;
            return filePath[..keep] + ellipsis + filePath[^keep..];
        }

        return startPart + separator + ellipsis + separator + string.Join(separator, endSegments);
    }

    /// <summary>
    /// <c>escapePath</c>: backslash-escapes the shell-special characters of a path, skipping a character that is already
    /// escaped (preceded by an odd number of backslashes).
    /// </summary>
    public static string EscapePath(string filePath)
    {
        var result = new System.Text.StringBuilder(filePath.Length + 8);
        for (var i = 0; i < filePath.Length; i++)
        {
            var c = filePath[i];
            var backslashes = 0;
            for (var j = i - 1; j >= 0 && filePath[j] == '\\'; j--)
            {
                backslashes++;
            }

            if (backslashes % 2 == 0 && ShellSpecialChars.Contains(c, StringComparison.Ordinal))
            {
                result.Append('\\');
            }

            result.Append(c);
        }

        return result.ToString();
    }

    /// <summary>
    /// <c>unescapeShellSpecials</c>: removes the backslash before each shell-special character (<c>\ </c> → space), on any platform.
    /// Models and shells copy paths with their escapes; the tools work on the real file name.
    /// </summary>
    public static string UnescapeShellSpecials(string value)
    {
        if (value.IndexOf('\\', StringComparison.Ordinal) < 0)
        {
            return value;
        }

        var result = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length && ShellSpecialChars.Contains(value[i + 1], StringComparison.Ordinal))
            {
                continue;
            }

            result.Append(value[i]);
        }

        return result.ToString();
    }

    /// <summary>
    /// <c>unescapePath</c>: <see cref="UnescapeShellSpecials"/> on POSIX; on Windows the path is returned as is (a backslash is a
    /// separator there, and unescaping would corrupt <c>C:\(v2)\file.txt</c>).
    /// </summary>
    public static string UnescapePath(string filePath) => OperatingSystem.IsWindows() ? filePath : UnescapeShellSpecials(filePath);

    /// <summary>
    /// <c>resolvePath</c>: expands a leading <c>~</c> to the home directory and resolves a relative path against
    /// <paramref name="baseDir"/> (default: the current directory).
    /// </summary>
    public static string ResolvePath(string? baseDir, string relativePath)
    {
        var expanded = ExpandTilde(relativePath);
        return Path.IsPathRooted(expanded) ? expanded : Path.GetFullPath(expanded, baseDir ?? Directory.GetCurrentDirectory());
    }

    private static string ExpandTilde(string path)
    {
        if (path.Length == 0)
        {
            return string.Empty;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path == "~")
        {
            return home;
        }

        if (path is "~/" or "~\\")
        {
            return home + Path.DirectorySeparatorChar;
        }

        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            return Path.Combine(home, path[2..]);
        }

        if (path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var rest = path[2..];
            var hasTrailingSeparator = rest.EndsWith('/') || rest.EndsWith('\\');
            var expanded = Path.Combine([home, .. rest.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)]);
            return hasTrailingSeparator ? expanded + Path.DirectorySeparatorChar : expanded;
        }

        return path;
    }

    private static string? TryReadLink(string candidate)
    {
        try
        {
            return new FileInfo(candidate).LinkTarget;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<string> SplitSegments(string path) =>
        [.. path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)];
}
