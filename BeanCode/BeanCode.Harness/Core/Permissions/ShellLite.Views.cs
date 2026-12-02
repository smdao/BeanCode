using System.Text.RegularExpressions;

namespace BeanCode.Harness.Core.Permissions;

// Rule views (plan A-08, WP7a): what a deny or ask rule is tested against. A deny rule that protects only the text the model happened to write is a
// rule that protects nothing, so one command is turned into many candidate simple-command strings and the rule fires when ANY of them matches.
// Over-matching is the safe direction here (a deny/ask that fires too often costs a confirmation or a retry, one that fires too rarely is a bypass).
// Residual risk (R-02): indirect execution through interpreters, scripts, aliases, variables (`a=rm; $a x`), `awk system()`, `make`, git hooks.

public static partial class ShellLite
{
    private const int MaxViewDepth = 5;
    private const int MaxCandidates = 512;
    private const int MaxCollectCalls = 600;
    private const int MaxViewInputLength = 100_000;

    // Commands that run another command (or are control-flow words that precede one). The rest of their words is searched for the real command.
    private static readonly HashSet<string> WrapperCommands = new(StringComparer.Ordinal)
    {
        "env", "sudo", "doas", "command", "exec", "nohup", "time", "nice", "ionice", "xargs", "timeout", "stdbuf", "setsid", "builtin", "eval",
        "watch", "strace", "ltrace", "chroot", "unbuffer", "script", "su", "runuser", "flock", "parallel",
        "bash", "sh", "zsh", "dash", "ksh", "ash", "csh", "tcsh", "fish", "busybox",
        "{", "!", "if", "then", "else", "elif", "do", "while", "until", "coproc",
    };

    /// <summary>True for a command that runs another command (<c>env sudo xargs bash eval ...</c>), judged on its base name.</summary>
    internal static bool IsWrapperCommand(string name) =>
        WrapperCommands.Contains(name.Contains('/', StringComparison.Ordinal) ? name[(name.LastIndexOf('/') + 1)..] : name);

    private static readonly HashSet<string> FindExecOptions = new(StringComparer.Ordinal) { "-exec", "-execdir", "-ok", "-okdir" };

    private static readonly Regex IfsExpansion = new(@"\$\{IFS\}|\$IFS(\$9)?", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly char[] OverSplitSeparators = [';', '&', '|', '\n', '(', ')', '{', '}', '`', '$'];

    /// <summary>
    /// Every simple-command string a deny or ask rule must be tested against for <paramref name="command"/>: the segments of the string-level splitter
    /// and of the tokenizer; for a command that did not parse, the raw text and a naive over-split on <c>; &amp; | \n ( ) { } ` $</c>; and, for each,
    /// the dequoted words (<c>r\m</c>, <c>"rm"</c>, <c>r''m</c> → <c>rm</c>), the <c>$IFS</c>-normalised text, the command with its path stripped
    /// (<c>/bin/rm</c> → <c>rm</c>), the command without leading <c>VAR=value</c> assignments, and the rest of the words after a wrapper
    /// (<c>env sudo nohup time xargs eval bash -c 'rm x' find -exec rm</c>, control-flow words) — recursively.
    /// </summary>
    public static IReadOnlyList<string> GetRuleMatchCandidates(string command) => GetRuleMatchCandidates(command, out _);

    /// <summary>
    /// As <see cref="GetRuleMatchCandidates(string)"/>; <paramref name="complete"/> is false when the work was capped (nesting deeper than
    /// <c>MaxViewDepth</c>, too many candidates or too much work). A caller must then not trust "no rule matched": the unreachable part may hold the
    /// command a deny rule is looking for, so the PermissionManager asks instead of allowing.
    /// </summary>
    public static IReadOnlyList<string> GetRuleMatchCandidates(string command, out bool complete)
    {
        ArgumentNullException.ThrowIfNull(command);
        var context = new ViewContext();
        if (command.Length > MaxViewInputLength)
        {
            // too long to expand: the raw text and the string-level split only, and the caller is told the result is partial
            context.Add(command.Trim());
            foreach (var segment in SplitCompoundCommandSegments(command))
            {
                context.Add(segment.Command);
            }

            complete = false;
            return context.Result;
        }

        Collect(command, 0, context);

        // `v=rm; $v -rf /`: a variable the command itself assigns is substituted wherever it is used, and the result is read as one more spelling
        var substituted = SubstituteAssignedVariables(command);
        if (substituted != command)
        {
            Collect(substituted, 0, context);
        }

        complete = !context.Incomplete;
        return context.Result;
    }

    // NAME=value with an unquoted, single- or double-quoted value (a prefix assignment, a lone assignment, `export NAME=value`, `local`, `declare`)
    private static readonly Regex SimpleAssignment = new(
        @"(?<![\w$])([A-Za-z_][A-Za-z0-9_]*)=(""([^""\\]*)""|'([^']*)'|[^\s;&|()<>`$""']*)",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Replaces <c>$name</c> / <c>${name}</c> by the value the same command assigns to <c>name</c> (the last assignment wins). Position-insensitive on purpose: it can
    /// only add spellings. Anything cleverer (<c>read</c>, <c>printf -v</c>, arrays, loops, <c>eval</c> built strings) is the documented residual risk (R-02).
    /// </summary>
    internal static string SubstituteAssignedVariables(string command)
    {
        if (!command.Contains('=', StringComparison.Ordinal) || !command.Contains('$', StringComparison.Ordinal))
        {
            return command;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in SimpleAssignment.Matches(command))
        {
            values[match.Groups[1].Value] = match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Success ? match.Groups[4].Value : match.Groups[2].Value;
        }

        if (values.Count == 0)
        {
            return command;
        }

        return UseOfVariable.Replace(command, m =>
        {
            var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return values.TryGetValue(name, out var value) ? value : m.Value;
        });
    }

    private static readonly Regex UseOfVariable = new(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}|\$([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private sealed class ViewContext
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly HashSet<string> _collected = new(StringComparer.Ordinal);
        private int _calls;

        public List<string> Result { get; } = [];

        public bool Incomplete { get; set; }

        public void Add(string text)
        {
            if (text.Length == 0 || _seen.Contains(text))
            {
                return;
            }

            if (Result.Count >= MaxCandidates)
            {
                Incomplete = true;
                return;
            }

            _seen.Add(text);
            Result.Add(text);
        }

        /// <summary>True once per distinct command, within the work budget.</summary>
        public bool TryEnter(string command)
        {
            if (!_collected.Add(command))
            {
                return false;
            }

            if (++_calls > MaxCollectCalls)
            {
                Incomplete = true;
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Removes the leading <c>VAR=value</c> words of the first segment (<c>stripLeadingVariableAssignments</c>); the rest is returned as written. A command
    /// that cannot be read with certainty is returned trimmed, unchanged.
    /// </summary>
    internal static string StripLeadingVariableAssignments(string command)
    {
        var trimmed = Utils.JsCompat.Trim(command);
        if (trimmed.Length == 0)
        {
            return trimmed;
        }

        var parse = Parse(trimmed);
        if (!parse.Parsed || parse.Segments.Count == 0)
        {
            return trimmed;
        }

        var words = parse.Segments[0].Words;
        var skip = 0;
        while (skip < words.Count && words[skip].IsAssignment)
        {
            skip++;
        }

        if (skip == 0)
        {
            return trimmed;
        }

        // only assignments in the first segment: what follows (an operator and the next commands, if any) is left to match
        return skip == words.Count ? trimmed[words[^1].End..].TrimStart(' ', '\t') : trimmed[words[skip].Start..];
    }

    private static void Collect(string command, int depth, ViewContext context)
    {
        if (!context.TryEnter(command))
        {
            return;
        }

        var parse = Parse(command);
        var bases = new List<string>();
        foreach (var segment in SplitCompoundCommandSegments(command))
        {
            bases.Add(segment.Command);
        }

        if (parse.Parsed)
        {
            bases.AddRange(parse.Segments.Select(static s => s.Text));
        }
        else
        {
            // decode first: splitting on `$` would destroy `$'\x72m'` before it can be read
            foreach (var variant in Variants(command))
            {
                bases.Add(variant.Trim());
                bases.AddRange(variant.Split(OverSplitSeparators, StringSplitOptions.RemoveEmptyEntries).Select(static p => p.Trim()));
            }
        }

        foreach (var segment in bases)
        {
            foreach (var variant in Variants(segment))
            {
                ExpandSegment(variant, depth, context);
            }
        }
    }

    private static void ExpandSegment(string segment, int depth, ViewContext context)
    {
        var text = segment.Trim();
        if (text.Length == 0)
        {
            return;
        }

        context.Add(text);
        context.Add(StripQuoting(text));

        foreach (var words in WordLists(text))
        {
            if (words.Count == 0)
            {
                continue;
            }

            context.Add(string.Join(' ', words));

            var first = FirstCommandIndex(words);
            if (first >= words.Count)
            {
                continue;
            }

            if (first > 0)
            {
                context.Add(string.Join(' ', words.Skip(first)));
            }

            var name = words[first];
            var baseName = name.Contains('/', StringComparison.Ordinal) ? name[(name.LastIndexOf('/') + 1)..] : name;
            if (baseName.Length > 0 && !ReferenceEquals(baseName, name))
            {
                context.Add(string.Join(' ', words.Skip(first).Skip(1).Prepend(baseName)));
            }

            var unwraps = WrapperCommands.Contains(baseName) || baseName == "find";
            if (depth >= MaxViewDepth)
            {
                context.Incomplete |= unwraps;
                continue;
            }

            if (WrapperCommands.Contains(baseName))
            {
                // the real command can follow any number of options and option values
                for (var j = first + 1; j < Math.Min(words.Count, first + 12); j++)
                {
                    Collect(string.Join(' ', words.Skip(j)), depth + 1, context);
                }
            }
            else if (baseName == "find")
            {
                for (var j = first + 1; j < words.Count - 1; j++)
                {
                    if (FindExecOptions.Contains(words[j]))
                    {
                        Collect(string.Join(' ', words.Skip(j + 1)), depth + 1, context);
                    }
                }
            }
        }
    }

    /// <summary>
    /// The spellings a segment can have after the shell expanded what a static reading can know: ANSI-C strings decoded (<c>$'\x72m'</c> is <c>rm</c>), <c>$IFS</c>
    /// as a blank, defaults of unset variables used (<c>${v:-rm}</c>) and the remaining variable expansions dropped (an unset <c>$v</c> vanishes, so
    /// <c>$v rm</c> runs <c>rm</c>). A variable that the command itself assigns earlier (<c>v=rm; $v x</c>) is out of reach: documented residual risk (R-02).
    /// </summary>
    private static IEnumerable<string> Variants(string segment)
    {
        // A backslash-newline is a line continuation (`v=rm\<NL>-c` is the single word `v=rm-c`) — except at the end of a comment, where bash still ends the
        // comment at the newline. Both readings are kept: with the newline (the commented line ends there) and joined.
        var joined = segment.Replace("\\\n", string.Empty, StringComparison.Ordinal);
        foreach (var text in joined == segment ? [segment] : new[] { segment, joined })
        {
            yield return text;

            // ANSI-C strings decoded on their own, without touching variables
            var decodedOnly = DecodeAnsiC(text);
            if (decodedOnly != text)
            {
                yield return decodedOnly;
            }

            // expansions first, decoding last: `$v$'\x72m'` is `rm` (an unset `$v`), and decoding first would glue `$v` and `rm` into the variable `$vrm`
            var spaced = IfsExpansion.Replace(text, " ");
            var defaulted = DefaultedExpansion.Replace(spaced, "${1}");
            var bare = VariableExpansion.Replace(defaulted, string.Empty);
            if (bare != text)
            {
                yield return bare;
                var decoded = DecodeAnsiC(bare);
                if (decoded != bare)
                {
                    yield return decoded;
                }
            }
        }
    }

    // ${name:-word}, ${name-word}, ${name:=word}, ${name=word} → word (what an unset variable expands to)
    private static readonly Regex DefaultedExpansion = new(@"\$\{[A-Za-z_][A-Za-z0-9_]*:?[-=]([^}]*)\}", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // $name, ${name}, $1, $@, $*, $#, $?, $$, $!, $-
    private static readonly Regex VariableExpansion = new(@"\$\{[A-Za-z_][A-Za-z0-9_]*\}|\$[A-Za-z_][A-Za-z0-9_]*|\$[0-9@*#?$!-]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Replaces every <c>$'...'</c> by its decoded content (the escapes of bash's ANSI-C quoting), unquoted. Over-approximate on purpose.</summary>
    internal static string DecodeAnsiC(string text)
    {
        if (!text.Contains("$'", StringComparison.Ordinal))
        {
            return text;
        }

        var result = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '\'')
            {
                i += 2;
                while (i < text.Length && text[i] != '\'')
                {
                    if (text[i] != '\\' || i + 1 >= text.Length)
                    {
                        result.Append(text[i++]);
                        continue;
                    }

                    i = DecodeEscape(text, i + 1, result);
                }

                continue; // the loop's i++ steps over the closing quote
            }

            result.Append(text[i]);
        }

        return result.ToString();
    }

    /// <summary>Decodes the escape whose first character after the backslash is at <paramref name="index"/>; returns the index after it.</summary>
    private static int DecodeEscape(string text, int index, System.Text.StringBuilder result)
    {
        var c = text[index];
        switch (c)
        {
            case 'a': result.Append('\a'); return index + 1;
            case 'b': result.Append('\b'); return index + 1;
            case 'e' or 'E': result.Append('\u001b'); return index + 1;
            case 'f': result.Append('\f'); return index + 1;
            case 'n': result.Append('\n'); return index + 1;
            case 'r': result.Append('\r'); return index + 1;
            case 't': result.Append('\t'); return index + 1;
            case 'v': result.Append('\v'); return index + 1;
            case 'x': return AppendNumber(text, index + 1, 16, 2, result);
            case 'u': return AppendNumber(text, index + 1, 16, 4, result);
            case 'U': return AppendNumber(text, index + 1, 16, 8, result);
            case >= '0' and <= '7': return AppendNumber(text, index, 8, 3, result);
            case 'c' when index + 1 < text.Length:
                result.Append((char)(text[index + 1] & 0x1f));
                return index + 2;
            default:
                // \ \' \" \? and anything unknown: the character itself
                result.Append(c);
                return index + 1;
        }
    }

    private static int AppendNumber(string text, int start, int radix, int maxDigits, System.Text.StringBuilder result)
    {
        var end = start;
        var value = 0L;
        while (end < text.Length && end - start < maxDigits && Uri.IsHexDigit(text[end]) && Convert.ToInt32(text[end].ToString(), 16) < radix)
        {
            value = (value * radix) + Convert.ToInt32(text[end].ToString(), 16);
            end++;
        }

        if (end == start)
        {
            result.Append(text[start - 1]); // `\x` without digits: the letter itself
        }
        else if (value is > 0 and <= 0x10FFFF && !(value is >= 0xD800 and <= 0xDFFF))
        {
            result.Append(char.ConvertFromUtf32((int)value));
        }

        return end;
    }

    /// <summary>The dequoted words of a segment: the tokenizer's values when it parses, otherwise the quote-stripped text split on whitespace.</summary>
    private static IEnumerable<List<string>> WordLists(string text)
    {
        var parse = Parse(text);
        if (parse.Parsed && parse.Segments.Count > 0)
        {
            foreach (var segment in parse.Segments)
            {
                yield return [.. segment.Words.Select(static w => w.Value)];
            }
        }
        else
        {
            // `r''m>|out` is the command `rm` with a redirection: put blanks around the operators before splitting
            var spaced = RedirectionOperator.Replace(StripQuoting(text), " ${0} ");
            yield return WithoutRedirections([.. spaced.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries)]);
        }
    }

    private static readonly Regex RedirectionOperator = new(@"[0-9]*(?:<<<|<<-?|&>>|&>|>>|>\||>&|<&|<>|>|<)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex RedirectionWord = new(@"^[0-9]*(?:<<<|<<-?|&>>|&>|>>|>\||>&|<&|<>|>|<)(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    /// <summary>Drops redirection operators and their targets from a naively split word list (`&gt; out rm x` is the command `rm x`).</summary>
    private static List<string> WithoutRedirections(List<string> words)
    {
        var result = new List<string>(words.Count);
        for (var i = 0; i < words.Count; i++)
        {
            var match = RedirectionWord.Match(words[i]);
            if (!match.Success)
            {
                result.Add(words[i]);
            }
            else if (match.Groups[1].Length == 0)
            {
                i++; // the target is the next word
            }
        }

        return result;
    }

    private static int FirstCommandIndex(List<string> words)
    {
        var index = 0;
        while (index < words.Count && AssignmentPattern.IsMatch(words[index]))
        {
            index++;
        }

        return index;
    }

    /// <summary>Removes the quote and escape characters, so <c>r\m</c>, <c>"rm"</c> and <c>r''m</c> read <c>rm</c>.</summary>
    internal static string StripQuoting(string text) => text.Replace("'", string.Empty, StringComparison.Ordinal)
        .Replace("\"", string.Empty, StringComparison.Ordinal)
        .Replace("\\", string.Empty, StringComparison.Ordinal);
}
