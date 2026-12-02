using System.Text;
using System.Text.RegularExpressions;

namespace BeanCode.Harness.Core.Permissions;

public static partial class ShellLite
{
    /// <summary>
    /// Reads <paramref name="command"/> the way bash would for the constructs ShellLite models (single/double quotes, backslash escapes, the
    /// separators <c>&amp;&amp; || ; | |&amp; &amp;</c> and newline, redirections, leading <c>VAR=value</c> assignments). Everything else — substitution,
    /// <c>${</c> with anything but a plain name, <c>$'</c>, subshells and groups, comments, here-documents, line continuations, <c>;;</c>, control characters, unterminated
    /// quotes, an empty command around an operator — makes the result <see cref="ShellParse.Parsed"/> false: the tokenizer never guesses.
    /// </summary>
    public static ShellParse Parse(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return new Scanner(command).Run();
    }

    private static readonly Regex AssignmentPattern = new("^[A-Za-z_][A-Za-z0-9_]*=", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private sealed class Scanner(string s)
    {
        private readonly List<ShellSegment> _segments = [];
        private readonly StringBuilder _value = new();
        private List<ShellWord> _words = [];
        private List<Redirection> _redirections = [];
        private int _i;
        private int _segmentStart;
        private string _lastTerminator = string.Empty;
        private bool _sawSubstitution;
        private string? _failure;

        // the word being read
        private int _wordStart = -1;
        private bool _literal = true;
        private bool _plainDigits = true;

        // a redirection operator waiting for its target word
        private (RedirectionKind Kind, string Operator, int? Fd)? _pending;

        public ShellParse Run()
        {
            while (_i < s.Length && _failure is null)
            {
                Step();
            }

            if (_failure is null)
            {
                EndWord();
            }

            if (_failure is null && _pending is not null)
            {
                Fail("missing redirection target");
            }

            if (_failure is null && _words.Count == 0 && _redirections.Count == 0 && _lastTerminator is "&&" or "||" or "|" or "|&")
            {
                Fail("incomplete command");
            }

            if (_words.Count > 0 || _redirections.Count > 0)
            {
                // the last segment (or, after a failure, whatever was read of it)
                var end = Math.Min(_i, s.Length);
                _segments.Add(new ShellSegment(TrimSeparators(s[_segmentStart..Math.Max(_segmentStart, end)]), string.Empty, _words, _redirections));
            }

            return new ShellParse(_failure is null, _failure, _segments, _sawSubstitution);
        }

        private void Step()
        {
            var c = s[_i];
            if (IsForbiddenControl(c))
            {
                Fail("control character");
                return;
            }

            switch (c)
            {
                case ' ' or '\t':
                    EndWord();
                    _i++;
                    break;
                case '\n':
                    EndWord();
                    OnOperator("\n");
                    break;
                case '\\':
                    Backslash();
                    break;
                case '\'':
                    SingleQuote();
                    break;
                case '"':
                    DoubleQuote();
                    break;
                case '$':
                    Dollar();
                    break;
                case '`':
                    _sawSubstitution = true;
                    Fail("command substitution");
                    break;
                case '#':
                    if (_wordStart < 0)
                    {
                        Fail("comment");
                    }
                    else
                    {
                        Append(c);
                    }

                    break;
                case ';':
                    EndWord();
                    if (Peek(1) is ';' or '&')
                    {
                        Fail("case terminator");
                    }
                    else
                    {
                        OnOperator(";");
                    }

                    break;
                case '&':
                    EndWord();
                    if (Peek(1) == '&')
                    {
                        OnOperator("&&");
                    }
                    else if (Peek(1) == '>')
                    {
                        StartRedirection();
                    }
                    else
                    {
                        OnOperator("&");
                    }

                    break;
                case '|':
                    EndWord();
                    OnOperator(Peek(1) == '|' ? "||" : Peek(1) == '&' ? "|&" : "|");
                    break;
                case '<' or '>':
                    StartRedirection();
                    break;
                case '(' or ')':
                    Fail("subshell or grouping");
                    break;
                case '*' or '?' or '[' or '{' or '}':
                    _literal = false;
                    Append(c);
                    break;
                case '~':
                    // tilde expansion happens at the start of a word and after `=` / `:`; `HEAD~1` is an ordinary word
                    if (_wordStart < 0 || s[_i - 1] is '=' or ':')
                    {
                        _literal = false;
                    }

                    Append(c);
                    break;
                default:
                    Append(c);
                    break;
            }
        }

        private static bool IsSimpleParameterName(ReadOnlySpan<char> name)
        {
            if (name.Length == 1 && "@*#?$!-".Contains(name[0], StringComparison.Ordinal))
            {
                return true;
            }

            if (name.Length > 0 && name.ToString().All(char.IsAsciiDigit))
            {
                return true;
            }

            if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
            {
                return false;
            }

            foreach (var c in name)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                {
                    return false;
                }
            }

            return true;
        }

        private char Peek(int offset) => _i + offset < s.Length ? s[_i + offset] : '\0';

        private static bool IsForbiddenControl(char c) => (c < 0x20 && c != '\t' && c != '\n') || c == 0x7f;

        private void Fail(string reason) => _failure ??= reason;

        private void Append(char c)
        {
            if (_wordStart < 0)
            {
                _wordStart = _i;
            }

            _value.Append(c);
            if (!char.IsAsciiDigit(c))
            {
                _plainDigits = false;
            }

            _i++;
        }

        private void BeginQuotedWord()
        {
            if (_wordStart < 0)
            {
                _wordStart = _i;
            }

            _plainDigits = false;
        }

        private void Backslash()
        {
            var next = Peek(1);
            if (_i + 1 >= s.Length)
            {
                Fail("trailing backslash");
            }
            else if (next == '\n')
            {
                Fail("line continuation");
            }
            else if (IsForbiddenControl(next))
            {
                Fail("control character");
            }
            else
            {
                BeginQuotedWord();
                _value.Append(next);
                _i += 2;
            }
        }

        private void SingleQuote()
        {
            var close = s.IndexOf('\'', _i + 1);
            if (close < 0)
            {
                Fail("unterminated single quote");
                return;
            }

            for (var k = _i + 1; k < close; k++)
            {
                if (IsForbiddenControl(s[k]))
                {
                    Fail("control character");
                    return;
                }
            }

            BeginQuotedWord();
            _value.Append(s, _i + 1, close - _i - 1);
            _i = close + 1;
        }

        private void DoubleQuote()
        {
            BeginQuotedWord();
            var k = _i + 1;
            while (true)
            {
                if (k >= s.Length)
                {
                    Fail("unterminated double quote");
                    return;
                }

                var c = s[k];
                if (IsForbiddenControl(c))
                {
                    Fail("control character");
                    return;
                }

                if (c == '"')
                {
                    _i = k + 1;
                    return;
                }

                if (c == '\\')
                {
                    var next = k + 1 < s.Length ? s[k + 1] : '\0';
                    if (next == '\n')
                    {
                        Fail("line continuation");
                        return;
                    }

                    if (next is '$' or '`' or '"' or '\\')
                    {
                        _value.Append(next);
                        k += 2;
                    }
                    else
                    {
                        _value.Append('\\');
                        k++;
                    }

                    continue;
                }

                if (c == '`')
                {
                    _sawSubstitution = true;
                    Fail("command substitution");
                    return;
                }

                if (c == '$')
                {
                    var next = k + 1 < s.Length ? s[k + 1] : '\0';
                    if (next == '(')
                    {
                        _sawSubstitution = true;
                        Fail("command substitution");
                        return;
                    }

                    if (next == '{')
                    {
                        // only the plain `${name}` form is read; operators inside the braces (`:-`, `@P`, `#`, `!`) can hide anything
                        var close = s.IndexOf('}', k + 2);
                        if (close < 0 || !IsSimpleParameterName(s.AsSpan(k + 2, close - k - 2)))
                        {
                            Fail("parameter expansion");
                            return;
                        }

                        _literal = false;
                        _value.Append(s, k, close - k + 1);
                        k = close + 1;
                        continue;
                    }

                    if (next == '[')
                    {
                        Fail("arithmetic expansion");
                        return;
                    }

                    _literal = false;
                }

                _value.Append(c);
                k++;
            }
        }

        private void Dollar()
        {
            var next = Peek(1);
            if (next == '(')
            {
                _sawSubstitution = true;
                Fail("command substitution");
            }
            else if (next == '{')
            {
                var close = s.IndexOf('}', _i + 2);
                if (close < 0 || !IsSimpleParameterName(s.AsSpan(_i + 2, close - _i - 2)))
                {
                    Fail("parameter expansion");
                    return;
                }

                if (_wordStart < 0)
                {
                    _wordStart = _i;
                }

                _plainDigits = false;
                _literal = false;
                _value.Append(s, _i, close - _i + 1);
                _i = close + 1;
            }
            else if (next is '\'' or '"')
            {
                Fail("ANSI-C or locale quoting");
            }
            else if (next == '[')
            {
                Fail("arithmetic expansion");
            }
            else
            {
                _literal = false;
                Append('$');
            }
        }

        private void StartRedirection()
        {
            // `2>&1>file`: the word before a `>` is the target of the pending `>&`, not a descriptor number
            if (_pending is not null)
            {
                EndWord();
                if (_pending is not null)
                {
                    Fail("missing redirection target");
                    return;
                }
            }

            int? fd = null;
            if (_wordStart >= 0 && _plainDigits && _literal && _value.Length > 0 && _value.Length <= 4)
            {
                fd = int.Parse(_value.ToString(), System.Globalization.CultureInfo.InvariantCulture);
                ResetWord();
            }
            else
            {
                EndWord();
            }

            var c = s[_i];
            var n1 = Peek(1);
            var n2 = Peek(2);
            (RedirectionKind Kind, string Operator) op;
            if (c == '>')
            {
                if (n1 == '(')
                {
                    _sawSubstitution = true;
                    Fail("process substitution");
                    return;
                }

                op = n1 switch
                {
                    '>' => (RedirectionKind.Append, ">>"),
                    '&' => (RedirectionKind.DupOutput, ">&"),
                    '|' => (RedirectionKind.Clobber, ">|"),
                    _ => (RedirectionKind.Output, ">"),
                };
            }
            else if (c == '<')
            {
                if (n1 == '(')
                {
                    _sawSubstitution = true;
                    Fail("process substitution");
                    return;
                }

                op = (n1, n2) switch
                {
                    ('<', '<') => (RedirectionKind.HereString, "<<<"),
                    ('<', '-') => (RedirectionKind.HereDoc, "<<-"),
                    ('<', _) => (RedirectionKind.HereDoc, "<<"),
                    ('&', _) => (RedirectionKind.DupInput, "<&"),
                    ('>', _) => (RedirectionKind.ReadWrite, "<>"),
                    _ => (RedirectionKind.Input, "<"),
                };
            }
            else
            {
                // `&>` / `&>>` (the caller checked the `>`)
                op = n2 == '>' ? (RedirectionKind.AppendAll, "&>>") : (RedirectionKind.OutputAll, "&>");
            }

            _pending = (op.Kind, op.Operator, fd);
            _i += op.Operator.Length;
        }

        private void ResetWord()
        {
            _value.Clear();
            _wordStart = -1;
            _literal = true;
            _plainDigits = true;
        }

        private void EndWord()
        {
            if (_wordStart < 0)
            {
                return;
            }

            var raw = s[_wordStart.._i];
            var value = _value.ToString();
            var word = new ShellWord(raw, value, _literal, false, _wordStart, _i);
            ResetWord();

            if (_pending is { } pending)
            {
                _redirections.Add(new Redirection(pending.Kind, pending.Operator, pending.Fd, word));
                _pending = null;
                if (pending.Kind == RedirectionKind.HereDoc)
                {
                    Fail("here-document");
                }

                return;
            }

            var isAssignment = _words.All(static w => w.IsAssignment) && AssignmentPattern.IsMatch(raw);
            _words.Add(isAssignment ? word with { IsAssignment = true } : word);
        }

        private void OnOperator(string op)
        {
            if (_failure is not null)
            {
                return;
            }

            if (_pending is not null)
            {
                Fail("missing redirection target");
                return;
            }

            var operatorIndex = _i;
            if (_words.Count == 0 && _redirections.Count == 0)
            {
                if (op == "\n")
                {
                    // a blank line (or a line break after `&&` / `||` / `|`)
                    _segmentStart = _i + 1;
                    _i++;
                    return;
                }

                Fail("empty command next to an operator");
                return;
            }

            _segments.Add(new ShellSegment(TrimSeparators(s[_segmentStart..operatorIndex]), op, _words, _redirections));
            _lastTerminator = op;
            _words = [];
            _redirections = [];
            _i += op.Length;
            _segmentStart = _i;
        }

        private static string TrimSeparators(string text) => text.Trim(' ', '\t', '\n');
    }
}
