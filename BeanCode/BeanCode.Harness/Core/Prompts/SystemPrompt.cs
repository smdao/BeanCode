using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Prompts;

/// <summary>
/// The system prompt segments, ordered stable to volatile (<c>SystemPromptLayers</c>, <c>core/prompts.ts:868-893</c>). Callers only
/// classify content into slots; <see cref="SystemPrompt.AssembleSystemPrompt"/> is the one place that knows the order.
/// </summary>
public sealed record SystemPromptLayers
{
    /// <summary>The base prompt (identity, mandates, tool guidance), fixed for the whole session.</summary>
    public required string Base { get; init; }

    /// <summary>The concatenated context files (the <c>BEANCODE.md</c> of the workspace, only when the host asked for it, plan A-13).</summary>
    public string? ContextFiles { get; init; }

    /// <summary>A caller-supplied append prompt.</summary>
    public string? AppendPrompt { get; init; }

    /// <summary>The auto-memory section (volatile; always last). Empty in this build.</summary>
    // TODO(port): S-45 auto-memory snapshots and recall (the managed memory section of the prompt) — skipped because memory is Phase 2/3
    public string? AutoMemory { get; init; }
    // TODO(port): S-70 SystemPromptLayers.mediaGuidance — skipped because the omni media-understanding layer is a spec non-goal
}

/// <summary>
/// The core system prompt (<c>core/prompts.ts</c>). One variant is rendered by hand into embedded resources (plan D-25): interactive role,
/// <c>todo_write</c> enabled, no output style, no code mode, the "Outside of Sandbox" section, the general tool-call examples; the git
/// section is a separate resource that is spliced in before the examples only for a git workspace. The text is upstream's, byte for byte,
/// with the tool-name constants substituted by the literal names; every deviation is recorded in <c>docs/port-notes.md</c> (DEV-C73).
/// </summary>
public static class SystemPrompt
{
    /// <summary>The heading of the examples section, where the git section is inserted (upstream renders the git section just before it).</summary>
    public const string ExamplesHeading = "# Examples (Illustrating Tone and Workflow)";

    private const string CoreResourceSuffix = ".core-system-prompt.md";
    private const string GitResourceSuffix = ".git-repository-section.md";

    private static readonly Lazy<string> CoreText = new(() => LoadResource(CoreResourceSuffix));
    private static readonly Lazy<string> GitText = new(() => LoadResource(GitResourceSuffix));

    // TODO(port): S-70 the system-prompt, identity and write-out file overrides, output styles, the sandbox/seatbelt/bwrap sections and the other tool-call example families — skipped because this port renders one fixed variant (D-25)

    /// <summary>
    /// <c>assembleSystemPrompt</c> (<c>prompts.ts:895-903</c>): base, then the context files, the append prompt and the auto memory, each
    /// behind a <c>---</c> separator and only when it has text.
    /// </summary>
    public static string AssembleSystemPrompt(SystemPromptLayers layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        return layers.Base + Suffix(layers.ContextFiles) + Suffix(layers.AppendPrompt) + Suffix(layers.AutoMemory);
    }

    /// <summary><c>buildSystemPromptSuffix</c> (<c>prompts.ts:857-860</c>).</summary>
    private static string Suffix(string? text)
    {
        var trimmed = text is null ? string.Empty : JsCompat.Trim(text);
        return trimmed.Length > 0 ? "\n\n---\n\n" + trimmed : string.Empty;
    }

    /// <summary>The base prompt, with the git-repository section when <paramref name="includeGitSection"/> is true (<c>buildDefaultBasePrompt</c>).</summary>
    public static string BuildBasePrompt(bool includeGitSection)
    {
        var core = CoreText.Value;
        var marker = core.IndexOf(ExamplesHeading, StringComparison.Ordinal);
        if (marker < 0)
        {
            throw new InvalidOperationException("The embedded system prompt has no examples section.");
        }

        // Upstream's template is: actions + "\n\n" + (git section | nothing) + "\n\n" + examples; the git section itself starts and ends with a newline.
        var head = core[..marker].TrimEnd('\n');
        var git = includeGitSection ? "\n" + GitText.Value + "\n" : string.Empty;
        return head + "\n\n" + git + "\n\n" + core[marker..];
    }

    /// <summary>
    /// <c>getCoreSystemPrompt</c> over <see cref="AssembleSystemPrompt"/>: the base prompt plus the optional layers.
    /// </summary>
    public static string GetCoreSystemPrompt(bool includeGitSection, string? contextFiles = null, string? appendPrompt = null, string? autoMemory = null) =>
        AssembleSystemPrompt(new SystemPromptLayers
        {
            Base = BuildBasePrompt(includeGitSection),
            ContextFiles = contextFiles,
            AppendPrompt = appendPrompt,
            AutoMemory = autoMemory,
        });

    /// <summary>
    /// <c>isGitRepository</c> (<c>utils/gitUtils.ts:117-144</c>): a <c>.git</c> entry (a directory, or a file for a worktree) in the directory or in
    /// any ancestor. <paramref name="exists"/> replaces the file-system probe (tests).
    /// </summary>
    public static bool IsGitRepository(string directory, Func<string, bool>? exists = null)
    {
        exists ??= static path => Directory.Exists(path) || File.Exists(path);
        try
        {
            var current = Path.GetFullPath(directory);
            while (true)
            {
                if (exists(Path.Combine(current, ".git")))
                {
                    return true;
                }

                var parent = Path.GetDirectoryName(current);
                if (parent is null || parent == current)
                {
                    return false;
                }

                current = parent;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string LoadResource(string suffix)
    {
        var assembly = typeof(SystemPrompt).Assembly;
        var name = assembly.GetManifestResourceNames().SingleOrDefault(n => n.EndsWith(suffix, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"The embedded resource '*{suffix}' is missing from {assembly.GetName().Name}.");
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);

        // A checkout with CRLF line endings must not change the prompt the model sees.
        return JsCompat.Trim(reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal));
    }
}
