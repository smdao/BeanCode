namespace BeanCode.Harness.Core.Permissions;

public static partial class ShellLite
{
    /// <summary>
    /// Fix round 4 (reviewer R-14, tester V3-01, DEV-C99): decides whether the working directory PROVABLY cannot have changed before any redirection of
    /// <paramref name="text"/> is performed, i.e. whether a relative redirection target may be judged against the directory the command starts in. It does not look for
    /// spellings of <c>cd</c>: it accepts only text that stays inside a small language it can read to the end, and answers "may change" (the reason, a non-null string) for
    /// everything else. A relative target after such an answer is a Deny (the model retries with an absolute path); an absolute one is judged as before.
    /// <para>
    /// What is accepted: simple commands whose COMMAND WORD is a plain unquoted literal (letters, digits, <c>_ . / + @ % , : = -</c>) that is not one of the shell's
    /// directory-changing or code-running builtins (<c>cd pushd popd eval source . exec builtin command trap set shopt unset alias unalias enable mapfile readarray</c>), separated by
    /// <c>; &amp; &amp;&amp; || | |&amp;</c> or newlines, in subshells <c>( )</c> and groups <c>{ }</c>, under <c>if then else elif fi while until do done for !</c>, with
    /// redirections, here-documents (the body is data and is skipped), comments, and arguments that may hold quotes without substitution, simple <c>$name</c> and
    /// <c>${name}</c>. Rejected: a non-literal or quoted or escaped command word (<c>$c</c>, <c>'cd'</c>, <c>c""d</c>, <c>\cd</c>, <c>${NOPE:-cd}</c>, <c>$'cd'</c>), <c>$(</c>,
    /// backticks, <c>$'</c>, <c>${...}</c> with anything but a name, a backslash-newline, function definitions, <c>case</c>, <c>select</c>, <c>time</c>, <c>coproc</c>,
    /// <c>[[</c>, process substitution, an unbalanced parenthesis. An unterminated quote ends the analysis: bash reads the rest as one word and runs nothing of that line.
    /// </para>
    /// <para>
    /// Fix round 5 (reviewer R-19, DEV-C106): where the scan and bash 3.2 read the same characters differently, the answer is "may change". An assignment prefix is
    /// <c>NAME=</c> or <c>NAME+=</c>; an element assignment <c>NAME[expr]=</c> is not a plain word; an assignment word directly followed by <c>(</c> (an array value, the
    /// command after it still runs) is not read; any <c>((</c> at the start of a command is not read (inside arithmetic <c>&lt;&lt;</c> is a shift, not a here-document);
    /// <c>$[</c> is not read (the same); a here-document with an UNQUOTED delimiter whose body has a line ending in a backslash is not read (bash joins the lines before it
    /// looks for the delimiter). The property test (<c>ShellLiteWorkingDirectoryPropertyTests</c>) runs generated programs under the real bash and checks "null means the
    /// directory never changes".
    /// </para>
    /// </summary>
    /// <returns><c>null</c> when the directory provably stays; otherwise why it may change.</returns>
    internal static string? WorkingDirectoryMayChange(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new CwdScanner(text).Run();
    }

    private sealed class CwdScanner(string text)
    {
        // Commands that change the directory of the shell itself, or run code the scan cannot read (and so may change it).
        private static readonly HashSet<string> Forbidden = new(StringComparer.Ordinal)
        {
            "cd", "pushd", "popd", "eval", "source", ".", "exec", "builtin", "command", "trap", "set", "shopt", "unset", "alias", "unalias", "enable",
            "mapfile", "readarray", // `-C callback` runs a command string in the current shell
        };

        // Words after which the next word is again a command.
        private static readonly HashSet<string> Introducers = new(StringComparer.Ordinal) { "if", "then", "else", "elif", "while", "until", "do", "!", "{" };

        // Words that end a compound command: what follows is redirections or a separator.
        private static readonly HashSet<string> Terminators = new(StringComparer.Ordinal) { "fi", "done", "}" };

        // Compound constructs the scan does not read.
        private static readonly HashSet<string> Unreadable = new(StringComparer.Ordinal) { "case", "esac", "in", "function", "select", "coproc", "time", "[[", "]]" };

        private readonly List<(string Delimiter, bool StripTabs, bool Quoted)> _heredocs = [];
        private int _i;
        private bool _commandPosition = true;
        private int _depth;

        public string? Run()
        {
            while (_i < text.Length)
            {
                var c = text[_i];
                switch (c)
                {
                    case ' ' or '\t':
                        _i++;
                        break;
                    case '\n':
                        _i++;
                        _commandPosition = true;
                        if (!SkipHeredocBodies())
                        {
                            return "a here-document body with a backslash at the end of a line is not read";
                        }

                        break;
                    case '#':
                        while (_i < text.Length && text[_i] != '\n')
                        {
                            _i++;
                        }

                        break;
                    case ';':
                        if (Peek(1) == ';')
                        {
                            return "a case terminator (;;) is not read";
                        }

                        _i++;
                        _commandPosition = true;
                        break;
                    case '&' when Peek(1) != '>':
                        _i += Peek(1) == '&' ? 2 : 1;
                        _commandPosition = true;
                        break;
                    case '|':
                        _i += Peek(1) is '|' or '&' ? 2 : 1;
                        _commandPosition = true;
                        break;
                    case '(':
                        if (!_commandPosition)
                        {
                            return "a parenthesis that does not open a subshell (a function definition?) is not read";
                        }

                        if (Peek(1) == '(')
                        {
                            // Fix round 5 (R-19): `((` is arithmetic when it closes with `))` and two nested subshells when it does not; inside arithmetic `<<` is a shift,
                            // not a here-document. The text is not read as either: any `((` at the start of a command is "may change".
                            return "an arithmetic command ((...)) is not read";
                        }

                        _depth++;
                        _i++;
                        break;
                    case ')':
                        if (--_depth < 0)
                        {
                            return "an unbalanced parenthesis";
                        }

                        _i++;
                        _commandPosition = false;
                        break;
                    case '<' or '>' or '&':
                        if (!Redirection(out var failure))
                        {
                            return failure;
                        }

                        break;
                    default:
                        if (!Word(out var wordFailure))
                        {
                            return wordFailure;
                        }

                        if (_ended)
                        {
                            return _depth == 0 ? null : "an unbalanced parenthesis";
                        }

                        break;
                }

                if (_ended)
                {
                    break;
                }
            }

            return _depth == 0 ? null : "an unbalanced parenthesis";
        }

        private bool _ended;

        private char Peek(int offset) => _i + offset < text.Length ? text[_i + offset] : '\0';

        /// <summary>Reads a redirection operator and its word (or here-document delimiter). Does not change whether a command is expected.</summary>
        private bool Redirection(out string failure)
        {
            failure = string.Empty;
            var c = text[_i];
            var heredoc = false;
            var stripTabs = false;
            if (c == '&')
            {
                _i += Peek(2) == '>' ? 3 : 2; // `&>` and `&>>`
            }
            else if (c == '<')
            {
                if (Peek(1) == '(')
                {
                    failure = "a process substitution is not read";
                    return false;
                }

                if (Peek(1) == '<' && Peek(2) == '<')
                {
                    _i += 3; // here-string
                }
                else if (Peek(1) == '<')
                {
                    heredoc = true;
                    stripTabs = Peek(2) == '-';
                    _i += stripTabs ? 3 : 2;
                }
                else
                {
                    _i += Peek(1) is '&' or '>' ? 2 : 1;
                }
            }
            else
            {
                if (Peek(1) == '(')
                {
                    failure = "a process substitution is not read";
                    return false;
                }

                _i += Peek(1) is '>' or '|' or '&' ? 2 : 1;
            }

            while (_i < text.Length && text[_i] is ' ' or '\t')
            {
                _i++;
            }

            if (!ReadWord(out var raw, out _, out var why))
            {
                failure = why;
                return false;
            }

            if (heredoc)
            {
                var delimiter = StripQuotes(raw);
                if (delimiter.Length == 0 || !delimiter.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-'))
                {
                    failure = "a here-document delimiter that is not a plain word is not read";
                    return false;
                }

                _heredocs.Add((delimiter, stripTabs, !string.Equals(delimiter, raw, StringComparison.Ordinal)));
            }

            return true;
        }

        /// <summary>Reads one word at the current position; in command position it is checked and decides what follows.</summary>
        private bool Word(out string failure)
        {
            failure = string.Empty;
            if (!ReadWord(out var raw, out var plain, out failure))
            {
                return false;
            }

            if (raw.Length == 0)
            {
                _i++; // a character the word reader did not take (cannot happen for a non-terminator); never loop
                return true;
            }

            // `2>file`, `10>&1`: digits glued to a redirection operator are a descriptor number, not a word
            if (_i < text.Length && text[_i] is '<' or '>' && raw.All(char.IsAsciiDigit))
            {
                return true;
            }

            if (!_commandPosition)
            {
                return true;
            }

            if (IsAssignment(raw))
            {
                if (_i < text.Length && text[_i] == '(')
                {
                    // `a=(1 2) cd ..` runs `cd` (measured on bash 3.2): the parenthesis is the VALUE of the assignment, not a subshell. Not read.
                    failure = "an array assignment `name=(...)` before a command is not read";
                    return false;
                }

                return true; // `FOO=1 cmd`, `FOO+=1 cmd`: still waiting for the command
            }

            if (!plain && raw is not ("[" or "!" or "{" or "}"))
            {
                failure = $"the command word '{Short(raw)}' is not a plain literal (a variable, a quote, an escape or an expansion could be a directory change)";
                return false;
            }

            if (Forbidden.Contains(raw))
            {
                failure = $"'{raw}' may change the working directory or run code that does";
                return false;
            }

            if (Unreadable.Contains(raw))
            {
                failure = $"'{raw}' opens a construct that is not read";
                return false;
            }

            if (Introducers.Contains(raw))
            {
                if (raw == "{")
                {
                    _depth++; // `{ ...; }` is balanced like a subshell
                }

                return true; // the next word is a command
            }

            if (Terminators.Contains(raw))
            {
                if (raw == "}" && --_depth < 0)
                {
                    failure = "an unbalanced brace";
                    return false;
                }

                _commandPosition = false;
                return true;
            }

            _commandPosition = false; // `for` and every ordinary command: what follows are words
            return true;
        }

        private static string Short(string raw) => raw.Length <= 40 ? raw : raw[..40] + "...";

        /// <summary>
        /// <c>NAME=value</c> and <c>NAME+=value</c> (fix round 5, R-19: the append form is an assignment prefix too). An element assignment <c>NAME[expr]=</c> /
        /// <c>NAME[expr]+=</c> contains a character that is not plain, so it never reaches here: as a command word it is "not a plain literal", i.e. "may change".
        /// </summary>
        private static bool IsAssignment(string raw)
        {
            var equals = raw.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                return false;
            }

            var nameEnd = raw[equals - 1] == '+' ? equals - 1 : equals;
            if (nameEnd <= 0 || !(char.IsAsciiLetter(raw[0]) || raw[0] == '_'))
            {
                return false;
            }

            for (var k = 1; k < nameEnd; k++)
            {
                if (!(char.IsAsciiLetterOrDigit(raw[k]) || raw[k] == '_'))
                {
                    return false;
                }
            }

            return true;
        }

        private static string StripQuotes(string raw) => string.Concat(raw.Where(static ch => ch is not ('\'' or '"' or '\\')));

        private static bool IsPlainChar(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '/' or '+' or '@' or '%' or ',' or ':' or '=' or '-';

        /// <summary>
        /// Reads a word up to the next blank, newline or operator. <paramref name="plain"/> is true when it is made of plain characters only (no quote, escape or
        /// expansion at all). False when the word holds something the scan does not read (<c>$(</c>, a backtick, <c>$'</c>, <c>${...}</c> with more than a name, a
        /// backslash-newline); an unterminated quote ends the analysis.
        /// </summary>
        private bool ReadWord(out string raw, out bool plain, out string failure)
        {
            failure = string.Empty;
            var start = _i;
            plain = true;
            while (_i < text.Length)
            {
                var ch = text[_i];
                if (ch is ' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')' or '<' or '>')
                {
                    break;
                }

                switch (ch)
                {
                    case '\'':
                        plain = false;
                        var close = text.IndexOf('\'', _i + 1);
                        if (close < 0)
                        {
                            _i = text.Length;
                            _ended = true; // nothing of this line runs: bash cannot parse it
                            raw = text[start.._i];
                            return true;
                        }

                        _i = close + 1;
                        break;
                    case '"':
                        plain = false;
                        if (!SkipDoubleQuoted(out failure))
                        {
                            raw = string.Empty;
                            return false;
                        }

                        if (_ended)
                        {
                            raw = text[start.._i];
                            return true;
                        }

                        break;
                    case '\\':
                        plain = false;
                        if (_i + 1 >= text.Length)
                        {
                            _i++; // a lone backslash at the very end
                        }
                        else if (text[_i + 1] == '\n')
                        {
                            raw = string.Empty;
                            failure = "a line continuation can join words";
                            return false;
                        }
                        else
                        {
                            _i += 2;
                        }

                        break;
                    case '`':
                        raw = string.Empty;
                        failure = "a command substitution is not read";
                        return false;
                    case '$':
                        plain = false;
                        if (!SkipDollar(out failure))
                        {
                            raw = string.Empty;
                            return false;
                        }

                        break;
                    default:
                        if (!IsPlainChar(ch))
                        {
                            plain = false;
                        }

                        _i++;
                        break;
                }
            }

            raw = text[start.._i];
            return true;
        }

        /// <summary>At a <c>$</c> outside quotes: <c>$name</c>, <c>${name}</c>, <c>$1</c> and the one-character specials are skipped; <c>$(</c>, <c>$'</c>, <c>$"</c> and other <c>${...}</c> are not read.</summary>
        private bool SkipDollar(out string failure)
        {
            failure = string.Empty;
            var next = Peek(1);
            if (next == '{')
            {
                var close = text.IndexOf('}', _i + 2);
                if (close < 0 || !IsSimpleName(text.AsSpan(_i + 2, close - _i - 2)))
                {
                    failure = "a ${...} expansion that is not a plain name is not read";
                    return false;
                }

                _i = close + 1;
                return true;
            }

            if (next is '(' or '[' or '\'' or '"')
            {
                failure = "$( $[ (an arithmetic expansion: its `<<` is a shift, not a here-document) $' and $\" are not read"; // fix round 5, R-19
                return false;
            }

            _i++;
            if (char.IsAsciiLetter(next) || next == '_')
            {
                while (_i < text.Length && (char.IsAsciiLetterOrDigit(text[_i]) || text[_i] == '_'))
                {
                    _i++;
                }
            }
            else if (char.IsAsciiDigit(next) || next is '@' or '*' or '#' or '?' or '$' or '!' or '-')
            {
                _i++;
            }

            return true;
        }

        private static bool IsSimpleName(ReadOnlySpan<char> name)
        {
            if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
            {
                return false;
            }

            foreach (var ch in name)
            {
                if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_'))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Skips a double-quoted part (the opening quote is at the current position). No substitution is allowed inside; unterminated ends the analysis.</summary>
        private bool SkipDoubleQuoted(out string failure)
        {
            failure = string.Empty;
            _i++;
            while (_i < text.Length)
            {
                var ch = text[_i];
                switch (ch)
                {
                    case '"':
                        _i++;
                        return true;
                    case '\\':
                        _i += 2;
                        break;
                    case '`':
                        failure = "a command substitution is not read";
                        return false;
                    case '$':
                        if (Peek(1) is '(' or '[')
                        {
                            failure = "a command substitution or an arithmetic expansion is not read";
                            return false;
                        }

                        if (Peek(1) == '{')
                        {
                            var close = text.IndexOf('}', _i + 2);
                            if (close < 0 || !IsSimpleName(text.AsSpan(_i + 2, close - _i - 2)))
                            {
                                failure = "a ${...} expansion that is not a plain name is not read";
                                return false;
                            }

                            _i = close + 1;
                        }
                        else
                        {
                            _i++;
                        }

                        break;
                    default:
                        _i++;
                        break;
                }
            }

            _i = text.Length;
            _ended = true;
            return true;
        }

        /// <summary>At the start of a line after a here-document operator: skips the body (up to a line equal to the delimiter) of every pending here-document.</summary>
        private bool SkipHeredocBodies()
        {
            foreach (var (delimiter, stripTabs, quoted) in _heredocs)
            {
                while (_i < text.Length)
                {
                    var end = text.IndexOf('\n', _i);
                    var line = end < 0 ? text[_i..] : text[_i..end];
                    _i = end < 0 ? text.Length : end + 1;
                    if (!quoted && line.EndsWith('\\'))
                    {
                        // The body of a here-document with an UNQUOTED delimiter has its backslash-newline pairs removed before the lines are compared with the
                        // delimiter (measured on bash 3.2: `EO\<newline>F` ends the body). The scan compares raw lines, so it cannot say where the body ends. Not read.
                        return false;
                    }

                    if ((stripTabs ? line.TrimStart('\t') : line) == delimiter)
                    {
                        break;
                    }
                }
            }

            _heredocs.Clear();
            return true;
        }
    }
}
