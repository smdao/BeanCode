using System.Text.RegularExpressions;

namespace BeanCode.Harness.Core.Permissions;

// Port of the string-level splitter of permissions/rule-parser.ts:885-1189 (`splitCompoundCommandSegments`). It is kept as upstream wrote it — the
// two backslash readings, the ANSI-C `$'…'` tracking, the `&`-versus-redirection logic, the CR-target rule — because every branch exists to close a
// concrete bypass (#11815, #11851, #11865): it is the splitter the deny and ask rule views are built on. The tokenizer in ShellLite.Parse.cs is
// stricter and is what allow decisions use; the two are never required to agree, every difference is resolved towards the restrictive answer.

public static partial class ShellLite
{
    /// <summary>Operator tokens that bound a command, longest first (<c>SHELL_OPERATORS</c>).</summary>
    private static readonly string[] ShellOperators = ["&&", "||", ";;", "|&", "|", ";", "&", "\n"];

    /// <summary>
    /// <c>BASH_WORD_SEPARATORS</c>: the characters bash's lexer treats as whitespace. JavaScript's <c>\s</c> (and <see cref="char.IsWhiteSpace(char)"/>) also
    /// match <c>\r</c>, <c>\v</c>, <c>\f</c>, NBSP and more, which bash treats as ordinary word characters (#11851).
    /// </summary>
    private static bool IsBashWordSeparator(char c) => c is ' ' or '\t' or '\n';

    // `(^|[ \t])(?:<<-?|[12]?>\||1>>|1>|>>|>|2>>|2>|&>>|&>|<)\r$` — the end of the string is `\z` here: .NET `$` also matches before a final `\n`.
    private static readonly Regex CrIsWholeRedirectTarget = new(
        @"(^|[ \t])(?:<<-?|[12]?>\||1>>|1>|>>|>|2>>|2>|&>>|&>|<)\r\z",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Trims only the whitespace bash's lexer discards (<c>trimBashWordSeparators</c>).</summary>
    private static string TrimBashWordSeparators(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsBashWordSeparator(text[start]))
        {
            start++;
        }

        while (end > start && IsBashWordSeparator(text[end - 1]))
        {
            end--;
        }

        return text[start..end];
    }

    private static int PrecedingBackslashCount(string command, int index)
    {
        var count = 0;
        for (var k = index - 1; k >= 0 && command[k] == '\\'; k--)
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Whether the <c>&amp;</c> at <paramref name="index"/> is the async operator rather than part of a redirection (<c>&amp;&gt;</c>, <c>&gt;&amp;</c>,
    /// <c>&lt;&amp;</c>); the backward scan is escape-aware and skips only bash word separators.
    /// </summary>
    private static bool IsAsyncOperator(string command, int index)
    {
        if (index + 1 < command.Length && command[index + 1] == '>')
        {
            return false;
        }

        for (var j = index - 1; j >= 0; j--)
        {
            var ch = command[j];
            if (IsBashWordSeparator(ch))
            {
                continue;
            }

            if (ch is '>' or '<')
            {
                // escaped, so a literal argument and the `&` still backgrounds
                return PrecedingBackslashCount(command, j) % 2 == 1;
            }

            return true;
        }

        return true;
    }

    private readonly record struct OperatorBoundary(int Start, int End, string Operator);

    /// <summary>
    /// Splits a compound command into its simple commands and keeps the operator that ended each. Scanned twice (bash's backslash reading and an
    /// escape-everywhere reading) and split wherever either scan finds an operator: comments, backtick bodies and here-documents are not modelled,
    /// and quotes inside them can fool bash's backslash reading where the other reading still splits.
    /// </summary>
    public static IReadOnlyList<CompoundCommandSegment> SplitCompoundCommandSegments(string command)
    {
        ArgumentNullException.ThrowIfNull(command);

        List<OperatorBoundary> boundaries;
        if (command.Contains('\\', StringComparison.Ordinal))
        {
            // OrderBy is stable, like the JavaScript sort the upstream merge relies on
            boundaries = [.. FindOperatorBoundaries(command, escapeEverywhere: false).Concat(FindOperatorBoundaries(command, escapeEverywhere: true)).OrderBy(static b => b.Start)];
        }
        else
        {
            boundaries = FindOperatorBoundaries(command, escapeEverywhere: false);
        }

        var segments = new List<CompoundCommandSegment>();
        var lastSplit = 0;
        foreach (var (start, end, op) in boundaries)
        {
            if (start < lastSplit)
            {
                continue;
            }

            // bash reads a CRLF's `\r` as part of the last word; it is dropped as a line ending unless it is the whole redirection target of the line
            var raw = command[lastSplit..start];
            var dropsLineEndingCr = op == "\n" && !CrIsWholeRedirectTarget.IsMatch(raw);
            var segment = TrimBashWordSeparators(dropsLineEndingCr && raw.EndsWith('\r') ? raw[..^1] : raw);
            if (segment.Length > 0)
            {
                segments.Add(new CompoundCommandSegment(segment, op));
            }

            lastSplit = end;
        }

        var lastSegment = TrimBashWordSeparators(command[lastSplit..]);
        if (lastSegment.Length > 0)
        {
            segments.Add(new CompoundCommandSegment(lastSegment, string.Empty));
        }

        return segments;
    }

    private static List<OperatorBoundary> FindOperatorBoundaries(string command, bool escapeEverywhere)
    {
        var boundaries = new List<OperatorBoundary>();
        var inSingle = false;
        var inDouble = false;
        var inAnsiC = false;
        var dollarPending = false;
        var escaped = false;
        // Nesting depth of `$(( … ))` / `(( … ))`: inside arithmetic a bare `&` is bitwise AND, not the async operator.
        var arithmeticDepth = 0;

        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            var ansiCIntroducer = dollarPending;
            dollarPending = false;

            if (escaped)
            {
                escaped = false;
                continue;
            }

            // In bash a backslash is literal inside a plain `'…'` but escapes inside ANSI-C `$'…'`.
            if (ch == '\\' && (escapeEverywhere || !(inSingle && !inAnsiC)))
            {
                // `$\⏎'…'` is still ANSI-C, so the pending `$` survives a continuation.
                if (i + 1 < command.Length && command[i + 1] == '\n')
                {
                    dollarPending = ansiCIntroducer;
                    i++;
                    continue;
                }

                escaped = true;
                continue;
            }

            if (ch == '\'' && !inDouble)
            {
                inAnsiC = inSingle ? false : ansiCIntroducer;
                inSingle = !inSingle;
                continue;
            }

            if (ch == '"' && !inSingle)
            {
                inDouble = !inDouble;
                continue;
            }

            if (inSingle || inDouble)
            {
                continue;
            }

            if (ch == '$')
            {
                // the second `$` of `$$` (the PID) cannot open `$'…'`
                dollarPending = !ansiCIntroducer;
                continue;
            }

            if (ch == '(' && i + 1 < command.Length && command[i + 1] == '(')
            {
                arithmeticDepth++;
                i++;
                continue;
            }

            if (arithmeticDepth > 0 && ch == ')' && i + 1 < command.Length && command[i + 1] == ')')
            {
                arithmeticDepth--;
                i++;
                continue;
            }

            foreach (var op in ShellOperators)
            {
                if (string.CompareOrdinal(command, i, op, 0, op.Length) != 0)
                {
                    continue;
                }

                // a bare `&` bounds a command only when it is the async operator
                if (op == "&" && (arithmeticDepth > 0 || !IsAsyncOperator(command, i)))
                {
                    continue;
                }

                // `>|` is the clobber override, not a pipe (an escaped `\>` is a literal argument, so the `|` after it still pipes)
                if ((op == "|" || op == "|&") && i > 0 && command[i - 1] == '>' && PrecedingBackslashCount(command, i - 1) % 2 == 0)
                {
                    continue;
                }

                boundaries.Add(new OperatorBoundary(i, i + op.Length, op));
                i += op.Length - 1;
                break;
            }
        }

        return boundaries;
    }
}
