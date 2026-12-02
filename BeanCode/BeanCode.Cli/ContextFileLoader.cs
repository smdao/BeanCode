using System.Text;

namespace BeanCode.Cli;

/// <summary>What <see cref="ContextFileLoader.Load"/> found: the text to put in the system prompt, and a warning for the user.</summary>
public sealed record ContextFileResult(string? Text, string? Warning);

/// <summary>
/// Loads <c>&lt;workspace&gt;/BEANCODE.md</c> into the system prompt. It is repository content the model will treat as instructions, so it is
/// opt-in (<c>--load-context-files</c>); a symbolic link that leaves the workspace is refused, and a file above <see cref="MaxBytes"/> is
/// ignored rather than cut in the middle of an instruction.
/// </summary>
public static class ContextFileLoader
{
    public const string FileName = "BEANCODE.md";

    /// <summary>The largest file read.</summary>
    public const int MaxBytes = 256 * 1024;

    public static ContextFileResult Load(string workspace, bool enabled)
    {
        if (!enabled)
            return new ContextFileResult(null, null);
        var path = Path.Combine(workspace, FileName);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return new ContextFileResult(null, null);
            // The real location decides: a link to a file outside the workspace would let a repository read any file into the prompt.
            var real = info.LinkTarget is null ? info.FullName : info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(real).StartsWith(root, StringComparison.Ordinal))
                return new ContextFileResult(null, $"{FileName} is a link that leaves the workspace; ignored.");
            if (new FileInfo(real).Length > MaxBytes)
                return new ContextFileResult(null, $"{FileName} is larger than {MaxBytes / 1024} KiB; ignored.");
            var text = File.ReadAllText(real, new UTF8Encoding(false)).Trim();
            return text.Length == 0
                ? new ContextFileResult(null, null)
                : new ContextFileResult($"--- Context from: {FileName} ---\n{text}\n--- End of Context from: {FileName} ---", null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ContextFileResult(null, $"{FileName} could not be read ({e.Message}); ignored.");
        }
    }
}
