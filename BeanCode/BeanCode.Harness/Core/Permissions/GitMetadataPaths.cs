using System.Globalization;

namespace BeanCode.Harness.Core.Permissions;

/// <summary>
/// A pure path rule for git's own metadata (plan A-32, DEV-C83, fix round 1 / tester finding V-01): is a path inside a <c>.git</c> directory (or is it the
/// <c>.git</c> file of a linked worktree or submodule)? Git reads its configuration and hooks from there — <c>core.fsmonitor</c>, <c>core.pager</c>,
/// <c>diff.external</c>, textconv/filter drivers, <c>core.hooksPath</c>, <c>.git/hooks/*</c> — so an edit of a file under <c>.git</c> is command execution the next time
/// anything runs git. The scheduler uses this rule to stop AUTO_EDIT from auto-approving such an edit (it asks instead). It is defence in depth only: git is never
/// read-only (A-33, every git command asks), and a path rule cannot see a repository fabricated from plain text files (DEV-C83). It is deliberately only a path rule: no <c>.gitignore</c> / <c>.gitattributes</c> / <c>.gitmodules</c> (git cannot run a
/// command from those without a driver defined in the config), no bare-repository detection (a workspace that IS a bare repository has its
/// <c>config</c> at its root), no inspection of file contents.
/// </summary>
/// <remarks>
/// The name comparison is case-insensitive on every platform (macOS and Windows file systems fold case, so <c>.GIT/config</c> is the same directory),
/// ignores Unicode format characters (zero-width joiners, bidi controls, BOM — HFS+ drops them from a name, which is why git itself checks for them) and,
/// for NTFS (not supported or tested in this build, A-26, but the rule costs nothing), also treats trailing dots/spaces and the 8.3 short name
/// <c>GIT~1</c> as <c>.git</c>. A false positive only costs a prompt; a false negative would be a bypass, so every doubt is resolved towards "this is git
/// metadata". YOLO and explicit allow rules do not consult this rule (YOLO approves everything that is not denied, as upstream).
/// </remarks>
public static class GitMetadataPaths
{
    private const string GitName = ".git";
    private const string ShortName = "git~";

    /// <summary>
    /// Whether <paramref name="segment"/> is one path component that names git's metadata: <c>.git</c> in any case, with any Unicode format characters
    /// dropped and any trailing dots or spaces ignored (or its NTFS short name <c>GIT~1</c>). <c>.gitignore</c>, <c>foo.git</c>, <c>git</c> and <c>.gi</c>
    /// are not.
    /// </summary>
    public static bool IsGitMetadataName(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);

        if (segment.Length < ShortName.Length)
        {
            return false;
        }

        var name = segment;
        foreach (var c in segment)
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                name = string.Concat(segment.Where(static ch => char.GetUnicodeCategory(ch) != UnicodeCategory.Format));
                break;
            }
        }

        name = name.TrimEnd('.', ' ');
        return string.Equals(name, GitName, StringComparison.OrdinalIgnoreCase) || IsShortName(name);
    }

    // `GIT~1`, `git~12`: the 8.3 alias NTFS gives `.git` (git's own is_ntfs_dotgit checks the same).
    private static bool IsShortName(string name) =>
        name.Length > ShortName.Length
        && name.StartsWith(ShortName, StringComparison.OrdinalIgnoreCase)
        && name.AsSpan(ShortName.Length).IndexOfAnyExceptInRange('0', '9') < 0;

    /// <summary>
    /// Whether any component of <paramref name="path"/> is a git metadata name (<see cref="IsGitMetadataName"/>). Purely lexical: resolve symbolic links and
    /// <c>..</c> first (the caller passes the realpath, plan T-06). Both <c>/</c> and the platform separator split the path.
    /// </summary>
    public static bool HasGitComponent(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        foreach (var segment in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsGitMetadataName(segment))
            {
                return true;
            }
        }

        return false;
    }
}
