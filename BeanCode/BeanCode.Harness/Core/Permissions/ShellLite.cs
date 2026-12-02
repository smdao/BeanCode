using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Permissions;

// ShellLite (plan A-08, WP7a) — a deliberately small, conservative shell command analyser. It is NOT a port of `shell-semantics.ts` (2778 lines,
// tree-sitter AST) and NOT a bash implementation: it models quoting, the command separators and redirections, and answers every question it
// cannot answer with certainty with "unparseable" / "not read-only". "Lean toward rejecting" (spec trap #8) is the rule for every decision here:
//
//   * L3 policy (`ClassifyDefaultPermission`): deny on command/process substitution, on a redirection whose target is not a literal path inside
//     the workspace, and on anything the tokenizer cannot parse that contains a substitution character; allow only a small read-only allowlist.
//   * Allow rules (PermissionManager) match only commands that parsed with certainty and need EVERY segment to match.
//   * Deny/ask rules also fire on unparseable commands, through several conservative views (`GetRuleMatchCandidates`).
//
// TODO(port): S-50 shell virtual operations (shell-semantics.ts), the AST-based read-only check (shellAstParser.ts) and Windows shells — skipped because the plan replaces them with this tokenizer (A-08); indirect execution through scripts and interpreters stays a documented residual risk (R-02, OQ-13)

/// <summary>Why a redirection exists and what it does (<c>&gt;</c>, <c>&gt;&gt;</c>, <c>&lt;</c>, here-documents, descriptor duplication...).</summary>
public enum RedirectionKind
{
    /// <summary><c>&gt;</c> (optionally <c>N&gt;</c>): truncating write.</summary>
    Output,

    /// <summary><c>&gt;&gt;</c>.</summary>
    Append,

    /// <summary><c>&gt;|</c>: write that overrides <c>noclobber</c>.</summary>
    Clobber,

    /// <summary><c>&lt;</c>.</summary>
    Input,

    /// <summary><c>&lt;&gt;</c>: opens the file for reading and writing.</summary>
    ReadWrite,

    /// <summary><c>&lt;&lt;</c> / <c>&lt;&lt;-</c>: the body is not modelled, so a here-document makes a command unparseable.</summary>
    HereDoc,

    /// <summary><c>&lt;&lt;&lt;</c>.</summary>
    HereString,

    /// <summary><c>&gt;&amp;</c>: duplicates a descriptor (<c>2&gt;&amp;1</c>) or, with a non-numeric word, writes both streams to a file.</summary>
    DupOutput,

    /// <summary><c>&lt;&amp;</c>.</summary>
    DupInput,

    /// <summary><c>&amp;&gt;</c>.</summary>
    OutputAll,

    /// <summary><c>&amp;&gt;&gt;</c>.</summary>
    AppendAll,
}

/// <summary>
/// One shell word. <see cref="Value"/> is the text after quote removal; <see cref="Literal"/> is false when the shell would expand it
/// (variable, glob, tilde, brace), i.e. when the argument is not exactly <see cref="Value"/>.
/// </summary>
public sealed record ShellWord(string Raw, string Value, bool Literal, bool IsAssignment, int Start, int End);

/// <summary>A redirection with its optional descriptor number and target word.</summary>
public sealed record Redirection(RedirectionKind Kind, string Operator, int? Fd, ShellWord? Target)
{
    /// <summary>True when the target names a file the shell opens (every kind except here-documents/strings and numeric descriptor duplication).</summary>
    public bool TargetIsFilePath => Kind switch
    {
        RedirectionKind.HereDoc or RedirectionKind.HereString => false,
        RedirectionKind.DupOutput or RedirectionKind.DupInput => Target is { } t && !IsDescriptorTarget(t.Value),
        _ => true,
    };

    /// <summary>True when the redirection writes (or may write) to <see cref="Target"/>.</summary>
    public bool WritesFile => TargetIsFilePath && Kind is not (RedirectionKind.Input or RedirectionKind.DupInput);

    /// <summary>True when the redirection reads <see cref="Target"/>.</summary>
    public bool ReadsFile => TargetIsFilePath && Kind is RedirectionKind.Input or RedirectionKind.ReadWrite;

    /// <summary>
    /// True for redirections with no effect on any file: numeric descriptor duplication (<c>2&gt;&amp;1</c>, <c>&gt;&amp;-</c>), here-strings,
    /// and the well-known device sinks <c>/dev/null</c>, <c>/dev/stdout</c>, <c>/dev/stderr</c> (<c>/dev/null</c>, <c>/dev/stdin</c> for input).
    /// </summary>
    public bool IsHarmless
    {
        get
        {
            if (Kind == RedirectionKind.HereString)
            {
                return true;
            }

            if (Kind == RedirectionKind.HereDoc)
            {
                return false;
            }

            if (!TargetIsFilePath)
            {
                return true;
            }

            if (Target is not { Literal: true } target)
            {
                return false;
            }

            return ReadsFile && !WritesFile
                ? target.Value is "/dev/null" or "/dev/stdin"
                : target.Value is "/dev/null" or "/dev/stdout" or "/dev/stderr";
        }
    }

    internal static bool IsDescriptorTarget(string value) =>
        value == "-" || (value.Length > 0 && value.All(char.IsAsciiDigit));
}

/// <summary>One simple command of a compound command.</summary>
/// <param name="Text">The raw text of the segment, trimmed of the separators bash discards (space, tab, newline).</param>
/// <param name="Terminator">The operator that ended it (<c>&amp;&amp; || ; | |&amp; &amp; \n</c>) or the empty string for the last segment.</param>
/// <param name="Words">The command words in order, redirections removed; leading <c>VAR=value</c> words have <see cref="ShellWord.IsAssignment"/>.</param>
public sealed record ShellSegment(string Text, string Terminator, IReadOnlyList<ShellWord> Words, IReadOnlyList<Redirection> Redirections)
{
    /// <summary>The first word that is not a <c>VAR=value</c> assignment, or null.</summary>
    public ShellWord? CommandWord => Words.FirstOrDefault(static w => !w.IsAssignment);

    public bool HasLeadingAssignment => Words.Count > 0 && Words[0].IsAssignment;
}

/// <summary>
/// The result of <see cref="ShellLite.Parse"/>. <see cref="Parsed"/> is true only when the tokenizer classified the whole command with
/// certainty (no substitution, no construct it does not model); otherwise <see cref="Segments"/> holds what was read before the failure
/// and must not be trusted for anything but deny-side analysis.
/// </summary>
public sealed record ShellParse(bool Parsed, string? Failure, IReadOnlyList<ShellSegment> Segments, bool SawSubstitution);

/// <summary>Answer of <see cref="ShellLite.ClassifyReadOnly"/>.</summary>
public enum ShellReadOnlyVerdict
{
    ReadOnly,
    NotReadOnly,
    Unparseable,
}

/// <summary>The L3 verdict of <see cref="ShellLite.ClassifyDefaultPermission"/> with a model-facing reason.</summary>
public sealed record ShellPermissionVerdict(PermissionDecision Decision, string Reason);

/// <summary>One segment of <see cref="ShellLite.SplitCompoundCommandSegments"/> with the operator that terminated it.</summary>
public sealed record CompoundCommandSegment(string Command, string Terminator);

/// <summary>A file access implied by a command, expressed as the tool whose rules apply to it (<c>read_file</c>, <c>list_directory</c>, <c>write_file</c>).</summary>
public sealed record ShellFileOperation(string VirtualTool, string FilePath);

/// <summary>See the header comment of this file.</summary>
public static partial class ShellLite
{
    /// <summary>The command/process substitution syntaxes a deny decision looks for in text the tokenizer could not read.</summary>
    private static readonly string[] SubstitutionMarkers = ["$(", "`", "<(", ">("];

    /// <summary>
    /// True when <paramref name="command"/> contains command or process substitution — <c>$(</c> (including <c>$((</c>), a backtick,
    /// <c>&lt;(</c>, <c>&gt;(</c> — outside single quotes. <c>echo 'a$(b)'</c> has none, <c>echo "a$(b)"</c> does. A command the tokenizer cannot read
    /// is judged on its raw text instead (any marker anywhere counts): over-reporting is the safe direction.
    /// </summary>
    public static bool HasSubstitution(string command)
    {
        var parse = Parse(command);
        return parse.SawSubstitution || (!parse.Parsed && ContainsSubstitutionMarker(command));
    }

    /// <summary>The redirections of every segment, in source order (best effort for a command that did not parse completely).</summary>
    public static IReadOnlyList<Redirection> GetRedirections(string command) =>
        [.. Parse(command).Segments.SelectMany(static s => s.Redirections)];

    /// <summary>
    /// Splits at every unquoted command separator (<c>&amp;&amp; || ; | |&amp; &amp; \n</c>), keeping the redirection forms of <c>&amp;</c> together.
    /// This is the conservative string-level splitter used for deny/ask rule matching, not the tokenizer.
    /// </summary>
    public static IReadOnlyList<string> SplitCompoundCommand(string command)
    {
        var commands = SplitCompoundCommandSegments(command).Select(static s => s.Command).ToList();
        return commands.Count > 0 ? commands : [command];
    }

    internal static bool ContainsSubstitutionMarker(string text)
    {
        foreach (var marker in SubstitutionMarkers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
