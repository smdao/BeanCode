namespace BeanCode.Harness.Core.Utils;

/// <summary>A path that failed workspace validation; the message is the one the model sees.</summary>
public sealed class PathValidationException(string message) : Exception(message);

/// <summary>Options of <see cref="PathValidation.ValidatePath"/> (<c>PathValidationOptions</c>, <c>utils/paths.ts:578-590</c>).</summary>
public sealed class PathValidationOptions
{
    /// <summary>Allows files as well as directories (default: directories only).</summary>
    public bool AllowFiles { get; init; }

    /// <summary>
    /// Allows paths outside the workspace; the caller is responsible for adjusting permissions (<c>ask</c>) for external paths.
    /// </summary>
    public bool AllowExternalPaths { get; init; }
}

/// <summary>Workspace-bound path validation (<c>validatePath</c> / <c>resolveAndValidatePath</c>, <c>utils/paths.ts:596-664</c>).</summary>
public static class PathValidation
{
    // TODO(port): S-91 the 1024-entry isDirectory cache of validatePath — skipped because it only saves a stat and could serve a stale answer after the directory was replaced by a file

    /// <summary>
    /// Verifies that <paramref name="resolvedPath"/> is inside the workspace (symlinks resolved, trap T-06), exists, and is a
    /// directory unless files are allowed.
    /// </summary>
    /// <exception cref="PathValidationException">Not within the workspace, missing, or not a directory.</exception>
    public static void ValidatePath(HarnessConfig config, string resolvedPath, PathValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        options ??= new PathValidationOptions();
        var isWithinWorkspace = config.Workspace.IsPathWithinWorkspace(resolvedPath);

        if (!options.AllowExternalPaths && !isWithinWorkspace)
        {
            throw new PathValidationException("Path is not within workspace");
        }

        // For an external path that is allowed, skip the filesystem checks: it may not exist on this machine and its
        // permissions are decided at run time.
        if (options.AllowExternalPaths && !isWithinWorkspace)
        {
            return;
        }

        bool isDirectory;
        if (Directory.Exists(resolvedPath))
        {
            isDirectory = true;
        }
        else if (File.Exists(resolvedPath))
        {
            isDirectory = false;
        }
        else
        {
            throw new PathValidationException($"Path does not exist: {resolvedPath}");
        }

        if (!options.AllowFiles && !isDirectory)
        {
            throw new PathValidationException($"Path is not a directory: {resolvedPath}");
        }
    }

    /// <summary>
    /// Resolves <paramref name="relativePath"/> against the target directory (<c>~</c> expanded) and validates it; an empty path
    /// is the target directory itself.
    /// </summary>
    public static string ResolveAndValidatePath(HarnessConfig config, string? relativePath, PathValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrEmpty(relativePath))
        {
            return config.TargetDir;
        }

        var resolved = PathUtils.ResolvePath(config.TargetDir, relativePath);
        ValidatePath(config, resolved, options);
        return resolved;
    }
}
