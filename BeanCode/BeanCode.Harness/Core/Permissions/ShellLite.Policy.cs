using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Permissions;

public static partial class ShellLite
{
    // The read-only allowlist lives in ShellLite.ReadOnly.cs (`ReadOnlyCommands`): per command, the exact options it accepts. `grep`, `rg`, `find`, `file` and
    // `git` are deliberately NOT on it (fix round 2: R-01, R-02) and every command not listed asks.

    // The commands whose path words the Read/Edit rule views attribute to read_file / list_directory (`GetFileOperations`). `file` and `git` are in it although
    // they are not read-only: a deny rule on the path they would open must still fire when the command is asked about.
    private static readonly HashSet<string> ReadFileCommands = new(StringComparer.Ordinal)
    {
        "cat", "head", "tail", "wc", "stat", "file", "realpath", "readlink",
    };

    /// <summary>
    /// Answers whether <paramref name="command"/> only reads: every segment is on the allowlist (<see cref="ReadOnlyCommands"/>: <c>ls cat head tail wc stat
    /// realpath readlink pwd echo whoami date uname id hostname which basename dirname printf true false</c>), every option it carries is one the
    /// specification lists EXACTLY (no attached value, no cluster with an unlisted letter, no <c>--opt=value</c>, no abbreviation), all words are literal (no
    /// variable, glob, tilde or brace), every path argument resolves — through symlinks — inside the workspace, no redirection writes or reads a real file,
    /// no assignment prefix, no background <c>&amp;</c>. <c>git</c> and <c>file</c> are never read-only. A command the tokenizer cannot read is
    /// <see cref="ShellReadOnlyVerdict.Unparseable"/>.
    /// </summary>
    public static ShellReadOnlyVerdict ClassifyReadOnly(string command, string cwd, WorkspaceContext workspace)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(cwd);
        ArgumentNullException.ThrowIfNull(workspace);

        var parse = Parse(command);
        if (!parse.Parsed)
        {
            return ShellReadOnlyVerdict.Unparseable;
        }

        if (parse.Segments.Count == 0)
        {
            return ShellReadOnlyVerdict.NotReadOnly;
        }

        // `$(`, a backtick, `<(` or `>(` ANYWHERE in the text, a single-quoted occurrence included, is never read-only (fix round 4, DEV-C100): it is inert for the tokenizer
        // and for bash in most places, but some shells expand a quoted word again (`>&'$(cmd)'` on macOS bash 3.2), and "inert unless a shell expands it again" is not
        // something an allow decision can rest on. The command asks; YOLO runs it.
        if (ContainsSubstitutionMarker(command))
        {
            return ShellReadOnlyVerdict.NotReadOnly;
        }

        var absoluteCwd = Path.GetFullPath(cwd);
        foreach (var segment in parse.Segments)
        {
            if (!IsReadOnlySegment(segment, absoluteCwd, workspace))
            {
                return ShellReadOnlyVerdict.NotReadOnly;
            }
        }

        return ShellReadOnlyVerdict.ReadOnly;
    }

    private static bool IsReadOnlySegment(ShellSegment segment, string cwd, WorkspaceContext workspace)
    {
        if (segment.Terminator == "&"
            || segment.Words.Count == 0
            || segment.HasLeadingAssignment
            || segment.Words.Any(static w => !w.Literal)
            || segment.Redirections.Any(static r => !r.IsHarmless))
        {
            return false;
        }

        // a command that is not listed (git and file included) is not read-only; a listed one only with the options its specification names
        if (!ReadOnlyCommands.TryGetValue(segment.Words[0].Value, out var spec))
        {
            return false;
        }

        var args = segment.Words.Skip(1).Select(static w => w.Value).ToList();
        return OptionsAreReadOnly(spec, args) && (!spec.PathArguments || PathArgumentsAreInside(args, cwd, workspace));
    }

    /// <summary>The path candidates of one argument: the argument itself, or the value of an <c>--option=value</c>; options and <c>-</c> have none.</summary>
    private static IEnumerable<string> PathCandidates(string arg)
    {
        if (arg.Length == 0 || arg is "-" or "--")
        {
            yield break;
        }

        if (arg[0] != '-')
        {
            yield return arg;
            yield break;
        }

        var equals = arg.IndexOf('=', StringComparison.Ordinal);
        if (equals > 0 && equals + 1 < arg.Length)
        {
            yield return arg[(equals + 1)..];
        }
    }

    private static bool PathArgumentsAreInside(List<string> args, string cwd, WorkspaceContext workspace)
    {
        // the working directory itself is read by `ls` and relative arguments resolve against it
        if (!workspace.IsPathWithinWorkspace(cwd))
        {
            return false;
        }

        // an option the specification accepted carries no path (no `=value`, no attached value); every other word is a path, and so is everything after `--`
        var endOfOptions = false;
        foreach (var arg in args)
        {
            if (!endOfOptions)
            {
                if (arg == "--")
                {
                    endOfOptions = true;
                    continue;
                }

                if (arg.Length > 1 && arg[0] == '-')
                {
                    continue;
                }
            }

            if (arg.Length == 0 || arg == "-")
            {
                continue;
            }

            var resolved = Path.IsPathRooted(arg) ? arg : Path.Combine(cwd, arg);
            if (!workspace.IsPathWithinWorkspace(resolved))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The L3 verdict of the shell tool (plan A-08): <c>Deny</c> on command/process substitution, on a redirection whose target is not a literal path
    /// inside the workspace, and on a command the tokenizer cannot read that contains a substitution character (a hard deny: neither a rule nor YOLO
    /// can lift it); <c>Allow</c> for a <see cref="ShellReadOnlyVerdict.ReadOnly"/> command; <c>Ask</c> for everything else.
    /// </summary>
    public static ShellPermissionVerdict ClassifyDefaultPermission(string command, string cwd, WorkspaceContext workspace)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(cwd);
        ArgumentNullException.ThrowIfNull(workspace);

        var parse = Parse(command);
        if (parse.SawSubstitution || (!parse.Parsed && ContainsSubstitutionMarker(command)))
        {
            return new ShellPermissionVerdict(
                PermissionDecision.Deny,
                "command or process substitution ($(...), backticks, <(...), >(...)) is not allowed: the commands it would run cannot be checked");
        }

        var absoluteCwd = Path.GetFullPath(cwd);

        // A relative redirection target is judged against the directory the command STARTS in, which is only right when nothing can change it first (fix round 4,
        // DEV-C99): the analysis reads the whole text and answers "may change" for everything it cannot read to the end, whatever the spelling.
        var cwdReason = WorkingDirectoryMayChange(command);

        // The redirections the tokenizer read — for a command it could not finish too (fix round 2, R-04): `echo hi > /etc/x # note` must not escape the
        // hard deny just because the comment stopped the tokenizer after the redirection.
        foreach (var segment in parse.Segments)
        {
            foreach (var redirection in segment.Redirections)
            {
                if (!redirection.TargetIsFilePath)
                {
                    continue;
                }

                if (redirection.Target is not { } target)
                {
                    return new ShellPermissionVerdict(PermissionDecision.Deny, "a redirection without a readable target cannot be checked");
                }

                if (!target.Literal)
                {
                    return new ShellPermissionVerdict(
                        PermissionDecision.Deny,
                        $"the redirection target '{target.Raw}' is not a literal path (it contains an expansion)");
                }

                // `>&word`, `1>&word`, `<&word` (fix round 4, tester V3-02, DEV-C102): some shells (macOS bash 3.2) expand the word a SECOND time after quote removal,
                // command substitution included, so a quoted `'$(cmd)'` is not inert there. A word that is not a descriptor must be plain, with no quote, escape or
                // expansion character at all.
                if (redirection.Kind is RedirectionKind.DupOutput or RedirectionKind.DupInput && !IsStrictPlainWord(target.Raw))
                {
                    return new ShellPermissionVerdict(PermissionDecision.Deny, DuplicationWordNotPlain(target.Raw));
                }

                if (redirection.IsHarmless)
                {
                    continue;
                }

                if (cwdReason is not null && !Path.IsPathRooted(target.Value))
                {
                    return new ShellPermissionVerdict(PermissionDecision.Deny, RelativeAfterDirectoryChange(target.Raw, cwdReason));
                }

                var resolved = Path.IsPathRooted(target.Value) ? target.Value : Path.Combine(absoluteCwd, target.Value);
                if (!workspace.IsPathWithinWorkspace(resolved))
                {
                    return new ShellPermissionVerdict(
                        PermissionDecision.Deny,
                        $"the redirection target '{target.Raw}' is outside the workspace");
                }
            }
        }

        if (!parse.Parsed)
        {
            // What the tokenizer did not reach (a subshell, a comment, a here-document, an unterminated quote ...) is judged on its raw text: a `>` or `<`
            // whose target cannot be shown to be inside the workspace is a deny (a false positive only costs the model a retry).
            if (UnsafeRedirectionInRawText(command, absoluteCwd, workspace, cwdReason) is { } rawReason)
            {
                return new ShellPermissionVerdict(PermissionDecision.Deny, rawReason);
            }

            return new ShellPermissionVerdict(PermissionDecision.Ask, $"the command could not be analysed ({parse.Failure})");
        }

        return ClassifyReadOnly(command, cwd, workspace) == ShellReadOnlyVerdict.ReadOnly
            ? new ShellPermissionVerdict(PermissionDecision.Allow, "read-only command inside the workspace")
            : new ShellPermissionVerdict(PermissionDecision.Ask, "the command is not on the read-only allowlist");
    }

    private static string RelativeAfterDirectoryChange(string target, string why) =>
        $"the redirection target '{target}' is relative and the working directory is not provably the one the command starts in ({why}): use an absolute path inside the workspace, or a single simple command";

    private static string DuplicationWordNotPlain(string word) =>
        $"the word '{word}' after a descriptor duplication (>&, <&) is expanded a second time by some shells, quotes or not: use a plain unquoted file name, or a descriptor number";

    /// <summary>True for a non-empty word of plain characters only (letters, digits and <c>_ . / @ % + = , : -</c>): no quote, escape, expansion, glob or brace character.</summary>
    private static bool IsStrictPlainWord(string raw)
    {
        if (raw.Length == 0)
        {
            return false;
        }

        foreach (var ch in raw)
        {
            if (!(ch < 0x80 ? char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '/' or '@' or '%' or '+' or '=' or ',' or ':' or '-' : char.IsLetterOrDigit(ch)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The raw-text fallback of the L3 redirection deny for a command the tokenizer could not read (fix round 2 R-04, DEV-C89; rewritten in fix round 3 after
    /// the tester's V2-01, DEV-C96). It FAILS CLOSED: every <c>&gt;</c> / <c>&lt;</c> in the text — quoted or not, in a comment or in a here-document body
    /// (over-reporting is the safe direction), whatever the operator (<c>&gt;&gt;</c>, <c>&gt;|</c>, <c>&amp;&gt;</c>, <c>N&gt;</c>, <c>&lt;&gt;</c>,
    /// <c>&lt;&lt;</c>, <c>&lt;&lt;&lt;</c>) — is a Deny unless the text right after it (optional blanks only: a newline or a backslash-newline in between is
    /// a Deny) is ONE shell word that <see cref="ReadPlainWord"/> can prove literal, and that word resolves inside the workspace. Exempt: numeric descriptor
    /// duplication (<c>2&gt;&amp;1</c>, <c>&gt;&amp;-</c>) and <c>/dev/null</c>, <c>/dev/stdout</c>, <c>/dev/stderr</c>, <c>/dev/stdin</c> (<c>/dev/fd/N</c> is NOT exempt: a descriptor the host leaked is not something a model should address, and the tokenizer path denies it too). After a
    /// directory change (<paramref name="cwdChangeReason"/> not null) a relative target cannot be judged: Deny.
    /// </summary>
    private static string? UnsafeRedirectionInRawText(string text, string cwd, WorkspaceContext workspace, string? cwdChangeReason)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is not ('>' or '<'))
            {
                continue;
            }

            var j = i + 1;
            var isDup = false;
            if (c == '<' && j < text.Length && text[j] == '<')
            {
                // `<<EOF`, `<<-EOF`, `<<<word`: judged like any other operator (a delimiter that is a plain word inside the workspace passes)
                j++;
                if (j < text.Length && text[j] is '<' or '-')
                {
                    j++;
                }
            }
            else if (c == '>' && j < text.Length && text[j] is '>' or '|')
            {
                j++; // `>>`, `>|`
            }
            else if (j < text.Length && text[j] == '&')
            {
                isDup = true; // `>&`, `<&`
                j++;
            }
            else if (c == '<' && j < text.Length && text[j] == '>')
            {
                j++; // `<>`
            }

            while (j < text.Length && text[j] is ' ' or '\t')
            {
                j++;
            }

            var wordStart = j;
            var word = ReadPlainWord(text, ref j);
            i = Math.Max(i, j - 1);
            if (word is null)
            {
                return "a redirection target that is not a plain literal word (it is missing, quoted in a way that cannot be shown safe, or contains an expansion, a "
                    + "backslash, a glob or a line continuation) cannot be checked";
            }

            if (isDup && !(word == "-" || word.All(char.IsAsciiDigit) || (word.Length > 1 && word[^1] == '-' && word[..^1].All(char.IsAsciiDigit)))
                && text.AsSpan(wordStart, j - wordStart).IndexOfAny('\'', '"') >= 0)
            {
                return DuplicationWordNotPlain(word); // quotes do not make the word of `>&word` inert (it is expanded again)
            }

            if (isDup && (word == "-" || (word.Length > 0 && word.All(char.IsAsciiDigit)) || (word.Length > 1 && word[^1] == '-' && word[..^1].All(char.IsAsciiDigit))))
            {
                continue; // `2>&1`, `>&-`, `3>&4-`: a descriptor, not a file
            }

            if (word is "/dev/null" or "/dev/stdout" or "/dev/stderr" or "/dev/stdin")
            {
                continue;
            }

            if (cwdChangeReason is not null && !Path.IsPathRooted(word))
            {
                return RelativeAfterDirectoryChange(word, cwdChangeReason);
            }

            var resolved = Path.IsPathRooted(word) ? word : Path.Combine(cwd, word);
            if (!workspace.IsPathWithinWorkspace(resolved))
            {
                return $"the redirection target '{word}' is outside the workspace";
            }
        }

        return null;
    }

    /// <summary>
    /// Reads ONE shell word at <paramref name="index"/> the way bash reads a redirection target, but only the part of the language that cannot surprise: adjacent
    /// parts are concatenated (<c>"sub"/..</c>, <c>./"x y"</c>); an unquoted part may hold letters, digits and <c>_ . / @ % + = , : -</c> (and non-ASCII letters or
    /// digits), no more; a single-quoted part may hold anything but a quote or a control character; a double-quoted part anything but a quote, <c>$</c>, a
    /// backtick, a backslash, <c>!</c> or a control character. The word ends at a blank, a newline or one of <c>; &amp; | ( ) &lt; &gt;</c> outside quotes (a carriage return is a word character for bash, so it is not a separator here; it is not plain either, so the word is not provable). Returns
    /// <c>null</c> — not provably literal — for anything else: no word at all, a leading <c>#</c>, a backslash (so also a line continuation), <c>$</c>, a backtick,
    /// <c>~</c>, a glob or brace character, an unterminated quote, an empty result. A false <c>null</c> costs a retry; a wrong word would be a bypass.
    /// </summary>
    private static string? ReadPlainWord(string text, ref int index)
    {
        var builder = new System.Text.StringBuilder();
        var sawPart = false;
        while (index < text.Length)
        {
            var ch = text[index];
            if (ch is ' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')' or '<' or '>') // a carriage return is NOT a separator: bash keeps it inside the word
            {
                break;
            }

            sawPart = true;
            if (ch == '\'')
            {
                var close = text.IndexOf('\'', index + 1);
                if (close < 0 || ContainsControl(text.AsSpan(index + 1, close - index - 1)))
                {
                    return null;
                }

                builder.Append(text, index + 1, close - index - 1);
                index = close + 1;
                continue;
            }

            if (ch == '"')
            {
                var close = text.IndexOf('"', index + 1);
                if (close < 0)
                {
                    return null;
                }

                var inner = text.AsSpan(index + 1, close - index - 1);
                if (ContainsControl(inner) || inner.IndexOfAny(['$', '`', '\\', '!']) >= 0)
                {
                    return null;
                }

                builder.Append(inner);
                index = close + 1;
                continue;
            }

            var plain = ch is '_' or '.' or '/' or '@' or '%' or '+' or '=' or ',' or ':' or '-'
                || (ch < 0x80 ? char.IsAsciiLetterOrDigit(ch) : char.IsLetterOrDigit(ch));
            if (!plain)
            {
                return null;
            }

            builder.Append(ch);
            index++;
        }

        return sawPart && builder.Length > 0 ? builder.ToString() : null;
    }

    private static bool ContainsControl(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The file accesses a fully parsed command implies, so Read/Edit rules can see them: file redirections (<c>write_file</c> / <c>read_file</c>) and
    /// the path arguments of the read-only allowlist (<c>cat head tail wc stat file realpath readlink git</c> → <c>read_file</c>, <c>ls</c> →
    /// <c>list_directory</c>). Deliberately tiny — the general shell virtual-operation analysis of upstream is skipped (S-50); a command that is
    /// not fully parsed yields nothing (it is never auto-approved anyway). Paths are returned un-normalised so symlink + <c>..</c> order stays exact.
    /// </summary>
    public static IReadOnlyList<ShellFileOperation> GetFileOperations(string command, string cwd)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(cwd);

        var parse = Parse(command);
        var operations = new List<ShellFileOperation>();
        if (!parse.Parsed)
        {
            return operations;
        }

        var absoluteCwd = Path.GetFullPath(cwd);
        foreach (var segment in parse.Segments)
        {
            foreach (var redirection in segment.Redirections)
            {
                if (redirection.TargetIsFilePath && redirection.Target is { Literal: true } target && !redirection.IsHarmless)
                {
                    if (redirection.WritesFile)
                    {
                        operations.Add(new ShellFileOperation(ToolNames.WRITE_FILE, Resolve(absoluteCwd, target.Value)));
                    }

                    if (redirection.ReadsFile)
                    {
                        operations.Add(new ShellFileOperation(ToolNames.READ_FILE, Resolve(absoluteCwd, target.Value)));
                    }
                }
            }

            if (segment.HasLeadingAssignment || segment.Words.Count == 0 || segment.Words.Any(static w => !w.Literal))
            {
                continue;
            }

            var name = segment.Words[0].Value;
            var args = segment.Words.Skip(1).Select(static w => w.Value).ToList();
            if (name == "ls")
            {
                var paths = args.SelectMany(PathCandidates).ToList();
                if (paths.Count == 0)
                {
                    operations.Add(new ShellFileOperation(ToolNames.LS, absoluteCwd));
                }

                operations.AddRange(paths.Select(p => new ShellFileOperation(ToolNames.LS, Resolve(absoluteCwd, p))));
            }
            else if (ReadFileCommands.Contains(name) || name == "git")
            {
                foreach (var candidate in args.SelectMany(PathCandidates))
                {
                    operations.Add(new ShellFileOperation(ToolNames.READ_FILE, Resolve(absoluteCwd, candidate)));

                    // `git show REV:path`
                    var colon = name == "git" ? candidate.IndexOf(':', StringComparison.Ordinal) : -1;
                    if (colon >= 0 && colon + 1 < candidate.Length)
                    {
                        operations.Add(new ShellFileOperation(ToolNames.READ_FILE, Resolve(absoluteCwd, candidate[(colon + 1)..])));
                    }
                }
            }
        }

        return operations;

        static string Resolve(string cwd, string path) => Path.IsPathRooted(path) ? path : Path.Combine(cwd, path);
    }
}
