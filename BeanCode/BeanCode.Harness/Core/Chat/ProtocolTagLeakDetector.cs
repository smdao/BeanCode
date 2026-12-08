using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Detects a model response that starts with leaked protocol tags (<c>LeadingProtocolTagLeakDetector</c>,
/// <c>llm-chat.ts:1960-2065</c>): a stream beginning with <c>&lt;analysis</c>/<c>&lt;summary</c> (open or close) is a
/// compression-prompt leak, and a JSON-looking start that contains <c>}&lt;/parameter&gt;&lt;/function&gt;</c> is a tool call
/// serialised into prose. Text is held back until the first characters decide which it is.
/// </summary>
/// <remarks>
/// JS semantics are kept where they matter (trap T-05): whitespace is the JS whitespace set (<see cref="JsCompat"/>), the sticky
/// <c>/[}\]]\s*&lt;\/parameter&gt;\s*&lt;\/function&gt;/iy</c> match is done by hand at an index, and the tag comparison is
/// ASCII case-insensitive (JS <c>i</c> never maps a non-ASCII letter onto an ASCII one).
/// </remarks>
public sealed class ProtocolTagLeakDetector
{
    private static readonly string[] ProtocolTagPrefixes = ["<analysis", "</analysis", "<summary", "</summary"];

    private enum State
    {
        Detecting,
        Json,
        Clean,
        Leaked,
    }

    private State _state = State.Detecting;
    private string _buffer = string.Empty;

    /// <summary>True once a leaked protocol tag was recognised.</summary>
    public bool Leaked => _state == State.Leaked;

    /// <summary>True while text is being held back (not yet known to be clean).</summary>
    public bool BlockingOutput => _state != State.Clean;

    /// <summary>Feeds visible text; returns what may be released now (possibly empty).</summary>
    public string Accept(string text)
    {
        if (_state == State.Clean)
        {
            return text;
        }

        if (_state == State.Leaked)
        {
            return string.Empty;
        }

        _buffer += text;
        if (_state == State.Json)
        {
            return string.Empty;
        }

        var candidate = JsCompat.TrimStart(_buffer).ToLowerInvariant();
        if (candidate.Length == 0)
        {
            return string.Empty;
        }

        if (ProtocolTagPrefixes.Any(prefix => prefix.StartsWith(candidate, StringComparison.Ordinal)))
        {
            return string.Empty;
        }

        foreach (var prefix in ProtocolTagPrefixes)
        {
            if (candidate.StartsWith(prefix, StringComparison.Ordinal)
                && candidate.Length > prefix.Length
                && IsTagTerminator(candidate[prefix.Length]))
            {
                _state = State.Leaked;
                _buffer = string.Empty;
                return string.Empty;
            }
        }

        if (candidate.StartsWith('{'))
        {
            _state = State.Json;
            return string.Empty;
        }

        if (candidate.StartsWith('['))
        {
            var normalized = RemoveJsWhiteSpace(candidate);
            if (normalized == "[")
            {
                return string.Empty;
            }

            if (normalized.StartsWith("[{", StringComparison.Ordinal))
            {
                _state = State.Json;
                return string.Empty;
            }
        }

        return Release();
    }

    /// <summary>Ends the stream's text; returns text that can now be released.</summary>
    public string Finish()
    {
        if (_state == State.Json)
        {
            if (HasLeakedToolCallTags(_buffer))
            {
                _state = State.Leaked;
                _buffer = string.Empty;
                return string.Empty;
            }

            return Release();
        }

        if (_state != State.Detecting)
        {
            return string.Empty;
        }

        var candidate = JsCompat.TrimStart(_buffer).ToLowerInvariant();
        if (candidate.Length > 0 && ProtocolTagPrefixes.Any(prefix => prefix.StartsWith(candidate, StringComparison.Ordinal)))
        {
            _state = State.Leaked;
            _buffer = string.Empty;
            return string.Empty;
        }

        return Release();
    }

    private string Release()
    {
        var output = _buffer;
        _state = State.Clean;
        _buffer = string.Empty;
        return output;
    }

    private static bool IsTagTerminator(char c) => JsCompat.IsJsWhiteSpace(c) || c is '/' or '>';

    private static string RemoveJsWhiteSpace(string text) => string.Concat(text.Where(c => !JsCompat.IsJsWhiteSpace(c)));

    /// <summary>
    /// <c>hasLeakedToolCallTags</c>: a <c>}</c> or <c>]</c> outside a JSON string that is followed (after whitespace) by
    /// <c>&lt;/parameter&gt;</c> and <c>&lt;/function&gt;</c>.
    /// </summary>
    public static bool HasLeakedToolCallTags(string text)
    {
        var inString = false;
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if ((c == '}' || c == ']') && MatchesLeakedTagsAt(text, i))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The sticky match of <c>/[}\]]\s*&lt;\/parameter&gt;\s*&lt;\/function&gt;/iy</c> at <paramref name="index"/>.</summary>
    private static bool MatchesLeakedTagsAt(string text, int index)
    {
        if (index >= text.Length || (text[index] != '}' && text[index] != ']'))
        {
            return false;
        }

        var position = index + 1;
        position = SkipWhiteSpace(text, position);
        if (!MatchesIgnoreAsciiCase(text, position, "</parameter>"))
        {
            return false;
        }

        position = SkipWhiteSpace(text, position + "</parameter>".Length);
        return MatchesIgnoreAsciiCase(text, position, "</function>");
    }

    private static int SkipWhiteSpace(string text, int position)
    {
        while (position < text.Length && JsCompat.IsJsWhiteSpace(text[position]))
        {
            position++;
        }

        return position;
    }

    private static bool MatchesIgnoreAsciiCase(string text, int position, string lowerAsciiLiteral)
    {
        if (position + lowerAsciiLiteral.Length > text.Length)
        {
            return false;
        }

        for (var i = 0; i < lowerAsciiLiteral.Length; i++)
        {
            var c = text[position + i];
            var folded = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            if (folded != lowerAsciiLiteral[i])
            {
                return false;
            }
        }

        return true;
    }
}
