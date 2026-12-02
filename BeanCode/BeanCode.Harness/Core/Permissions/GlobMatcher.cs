namespace BeanCode.Harness.Core.Permissions;

/// <summary>
/// A hand-written subset of the <c>picomatch</c> glob matcher (plan A-04: no third-party packages) with the behaviour the permission rules rely
/// on (<c>rule-parser.ts:1522-1548</c> calls <c>picomatch(pattern, { dot: true, nocase: false })</c>):
/// case-sensitive, <c>*</c> does not cross <c>/</c>, <c>**</c> as a whole path segment crosses segments and may match none (<c>a/**/b</c>
/// matches <c>a/b</c>, <c>a/**</c> matches <c>a</c>), <c>?</c>, <c>[abc]</c>, <c>[a-z]</c>, <c>[!a]</c>/<c>[^a]</c>, <c>{a,b}</c> (nested; braces
/// without a comma are literal) and <c>\</c> escapes. A wildcard never matches a <c>.</c> or <c>..</c> path segment (picomatch compiles
/// the same lookahead), so an unnormalised path such as <c>/src/../etc/passwd</c> cannot be reached through <c>/src/**</c>.
/// </summary>
/// <remarks>
/// There is no regular expression here: matching is a segment-wise dynamic programme (<c>O(pattern segments × path segments)</c>) plus a
/// linear two-pointer wildcard match inside a segment, so a model-supplied path cannot cause catastrophic backtracking
/// (trap T-05/T-19). Because <c>*</c> and <c>**</c> match every character other than <c>/</c> — including <c>\r</c>, <c>\n</c>,
/// U+2028 and U+2029 — the line-terminator pitfall of picomatch's <c>.</c>-based body (<c>neutralizeLineTerminators</c>, #11865) does
/// not exist and needs no substitution.
/// </remarks>
public static class GlobMatcher
{
    /// <summary>Upper bound for the alternatives a brace expansion may produce; a pattern that would exceed it keeps its braces literal.</summary>
    private const int MaxBraceAlternatives = 1024;

    /// <summary>True when <paramref name="path"/> matches <paramref name="pattern"/> (both use <c>/</c> separators).</summary>
    /// <param name="dot">When false, wildcards do not match a name that starts with a dot (picomatch's default).</param>
    /// <param name="ignoreCase">Compare characters case-insensitively (invariant), for the canonical matching of restrictive rules on a case-insensitive file system.</param>
    public static bool IsMatch(string pattern, string path, bool dot = true, bool ignoreCase = false)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(path);

        var pathSegments = SplitPath(path);
        foreach (var alternative in ExpandBraces(pattern))
        {
            if (MatchSegments(CompilePattern(alternative), pathSegments, dot, ignoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <c>picomatch.scan(pattern).base</c>: the leading directories of <paramref name="pattern"/> that contain no glob syntax (the whole
    /// pattern when it has none). An absolute pattern whose first directory is already a glob yields <c>/</c>; a relative one yields
    /// the empty string.
    /// </summary>
    public static string ScanBase(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (!HasMagic(pattern))
        {
            return pattern;
        }

        var segments = pattern.Split('/');
        var keep = new List<string>();
        foreach (var segment in segments)
        {
            if (HasMagic(segment))
            {
                break;
            }

            keep.Add(segment);
        }

        if (keep.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join('/', keep);
        return joined.Length == 0 && pattern.StartsWith('/') ? "/" : joined;
    }

    /// <summary>True when <paramref name="pattern"/> contains glob syntax (<c>* ? [ { \</c>).</summary>
    public static bool HasMagic(string pattern) => pattern.AsSpan().IndexOfAny("*?[{\\") >= 0;

    // ---- path / pattern segmentation -------------------------------------------------------------------------------

    /// <summary>
    /// Splits on <c>/</c>; an absolute path keeps one leading empty segment as its root marker and every other empty segment
    /// (<c>//</c>, a trailing <c>/</c>) is dropped, which makes a trailing slash insignificant.
    /// </summary>
    private static List<string> SplitPath(string value)
    {
        var result = new List<string>();
        if (value.Length == 0)
        {
            return result;
        }

        var parts = value.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0 || i == 0)
            {
                result.Add(parts[i]);
            }
        }

        return result;
    }

    // ---- brace expansion -------------------------------------------------------------------------------------------

    private static List<string> ExpandBraces(string pattern)
    {
        if (pattern.IndexOf('{', StringComparison.Ordinal) < 0)
        {
            return [pattern];
        }

        var results = new List<string>();
        var budget = MaxBraceAlternatives;
        Expand(pattern, results, ref budget);
        return results;
    }

    private static void Expand(string pattern, List<string> results, ref int budget)
    {
        if (!TryFindBrace(pattern, out var open, out var close, out var parts))
        {
            results.Add(pattern);
            return;
        }

        if (budget <= 0 || results.Count + parts.Count > MaxBraceAlternatives)
        {
            // too many alternatives: keep the pattern as written (braces literal) instead of exploding
            results.Add(pattern);
            return;
        }

        budget -= parts.Count;
        var prefix = pattern[..open];
        var suffix = pattern[(close + 1)..];
        foreach (var part in parts)
        {
            Expand(prefix + part + suffix, results, ref budget);
        }
    }

    /// <summary>Finds the first brace group with a top-level comma; braces without one are literal and skipped.</summary>
    private static bool TryFindBrace(string pattern, out int open, out int close, out List<string> parts)
    {
        open = close = -1;
        parts = [];
        var searchFrom = 0;
        while (searchFrom < pattern.Length)
        {
            var start = IndexOfUnescapedOpenBrace(pattern, searchFrom);
            if (start < 0)
            {
                return false;
            }

            var depth = 0;
            var inClass = false;
            var split = new List<int>();
            var end = -1;
            for (var i = start; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (c == '\\')
                {
                    i++;
                    continue;
                }

                if (inClass)
                {
                    if (c == ']')
                    {
                        inClass = false;
                    }

                    continue;
                }

                if (c == '[')
                {
                    inClass = true;
                }
                else if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        end = i;
                        break;
                    }
                }
                else if (c == ',' && depth == 1)
                {
                    split.Add(i);
                }
            }

            if (end > 0 && split.Count > 0)
            {
                open = start;
                close = end;
                var from = start + 1;
                foreach (var comma in split)
                {
                    parts.Add(pattern[from..comma]);
                    from = comma + 1;
                }

                parts.Add(pattern[from..end]);
                return true;
            }

            // no comma (or unbalanced): the braces are literal; look for the next group after this one
            searchFrom = start + 1;
        }

        return false;
    }

    private static int IndexOfUnescapedOpenBrace(string pattern, int from)
    {
        for (var i = from; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\')
            {
                i++;
            }
            else if (pattern[i] == '{')
            {
                return i;
            }
        }

        return -1;
    }

    // ---- pattern compilation ---------------------------------------------------------------------------------------

    private enum TokenKind
    {
        Literal,
        AnyChar,
        Star,
        Class,
    }

    private sealed record Token(TokenKind Kind, char Value = '\0', bool Negated = false, List<(char From, char To)>? Ranges = null);

    private sealed record PatternSegment(bool IsGlobstar, bool IsEmptyRoot, List<Token> Tokens);

    private static List<PatternSegment> CompilePattern(string pattern)
    {
        var result = new List<PatternSegment>();
        if (pattern.Length == 0)
        {
            return result;
        }

        var parts = pattern.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0)
            {
                if (i == 0)
                {
                    result.Add(new PatternSegment(false, true, []));
                }

                continue;
            }

            result.Add(part == "**" ? new PatternSegment(true, false, []) : new PatternSegment(false, false, CompileSegment(part)));
        }

        return result;
    }

    private static List<Token> CompileSegment(string segment)
    {
        var tokens = new List<Token>();
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            switch (c)
            {
                case '\\' when i + 1 < segment.Length:
                    tokens.Add(new Token(TokenKind.Literal, segment[++i]));
                    break;
                case '*':
                    // a run of stars inside one segment is one star
                    if (tokens.Count == 0 || tokens[^1].Kind != TokenKind.Star)
                    {
                        tokens.Add(new Token(TokenKind.Star));
                    }

                    break;
                case '?':
                    tokens.Add(new Token(TokenKind.AnyChar));
                    break;
                case '[':
                    if (TryParseClass(segment, i, out var token, out var next))
                    {
                        tokens.Add(token);
                        i = next;
                    }
                    else
                    {
                        tokens.Add(new Token(TokenKind.Literal, '['));
                    }

                    break;
                default:
                    tokens.Add(new Token(TokenKind.Literal, c));
                    break;
            }
        }

        return tokens;
    }

    private static bool TryParseClass(string segment, int start, out Token token, out int end)
    {
        token = null!;
        end = start;
        var i = start + 1;
        var negated = false;
        if (i < segment.Length && segment[i] is '!' or '^')
        {
            negated = true;
            i++;
        }

        var ranges = new List<(char From, char To)>();
        var first = true;
        while (i < segment.Length)
        {
            var c = segment[i];
            if (c == ']' && !first)
            {
                token = new Token(TokenKind.Class, Negated: negated, Ranges: ranges);
                end = i;
                return true;
            }

            first = false;
            if (c == '\\' && i + 1 < segment.Length)
            {
                c = segment[++i];
            }

            if (i + 2 < segment.Length && segment[i + 1] == '-' && segment[i + 2] != ']')
            {
                var to = segment[i + 2];
                var consumed = 2;
                if (to == '\\' && i + 3 < segment.Length)
                {
                    to = segment[i + 3];
                    consumed = 3;
                }

                ranges.Add((c, to));
                i += consumed + 1;
                continue;
            }

            ranges.Add((c, c));
            i++;
        }

        return false; // no closing bracket: the `[` is a literal
    }

    // ---- matching --------------------------------------------------------------------------------------------------

    private static bool IsDotSegment(string segment) => segment is "." or "..";

    private static bool MatchSegments(List<PatternSegment> pattern, List<string> path, bool dot, bool ignoreCase)
    {
        // reachable[j]: the pattern segments consumed so far can match exactly the first j path segments
        var reachable = new bool[path.Count + 1];
        reachable[0] = true;
        foreach (var segment in pattern)
        {
            var next = new bool[path.Count + 1];
            if (segment.IsGlobstar)
            {
                // `**` consumes zero or more segments, none of them `.`/`..` (nor, with dot: false, a dotfile)
                var open = false;
                for (var j = 0; j <= path.Count; j++)
                {
                    open = open || reachable[j];
                    next[j] = open;
                    if (j < path.Count && (IsDotSegment(path[j]) || (!dot && path[j].StartsWith('.'))))
                    {
                        open = false;
                    }
                }
            }
            else if (segment.IsEmptyRoot)
            {
                // the root marker of an absolute pattern matches the root marker of an absolute path
                if (path.Count > 0 && path[0].Length == 0 && reachable[0])
                {
                    next[1] = true;
                }
            }
            else
            {
                for (var j = 0; j < path.Count; j++)
                {
                    if (reachable[j] && path[j].Length > 0 && MatchSegment(segment.Tokens, path[j], dot, ignoreCase))
                    {
                        next[j + 1] = true;
                    }
                }
            }

            reachable = next;
        }

        return reachable[path.Count];
    }

    private static bool MatchSegment(List<Token> tokens, string text, bool dot, bool ignoreCase)
    {
        if (IsDotSegment(text))
        {
            // only a literal `.` / `..` in the pattern reaches a dot segment
            if (tokens.Count != text.Length)
            {
                return false;
            }

            for (var k = 0; k < tokens.Count; k++)
            {
                if (tokens[k].Kind != TokenKind.Literal || tokens[k].Value != text[k])
                {
                    return false;
                }
            }

            return true;
        }

        if (!dot && text[0] == '.' && !(tokens.Count > 0 && tokens[0].Kind == TokenKind.Literal && tokens[0].Value == '.'))
        {
            return false;
        }

        // Iterative wildcard matching: on a mismatch fall back to the last star and let it swallow one more character.
        int t = 0, s = 0, starToken = -1, starText = 0;
        while (s < text.Length)
        {
            if (t < tokens.Count && tokens[t].Kind == TokenKind.Star)
            {
                starToken = t++;
                starText = s;
            }
            else if (t < tokens.Count && TokenMatches(tokens[t], text[s], ignoreCase))
            {
                t++;
                s++;
            }
            else if (starToken >= 0)
            {
                t = starToken + 1;
                s = ++starText;
            }
            else
            {
                return false;
            }
        }

        while (t < tokens.Count && tokens[t].Kind == TokenKind.Star)
        {
            t++;
        }

        return t == tokens.Count;
    }

    private static bool TokenMatches(Token token, char c, bool ignoreCase)
    {
        switch (token.Kind)
        {
            case TokenKind.Literal:
                return token.Value == c || (ignoreCase && char.ToUpperInvariant(token.Value) == char.ToUpperInvariant(c));
            case TokenKind.AnyChar:
                return true;
            case TokenKind.Class:
                var inClass = false;
                foreach (var (from, to) in token.Ranges!)
                {
                    if ((c >= from && c <= to)
                        || (ignoreCase && ((char.ToLowerInvariant(c) >= from && char.ToLowerInvariant(c) <= to) || (char.ToUpperInvariant(c) >= from && char.ToUpperInvariant(c) <= to))))
                    {
                        inClass = true;
                        break;
                    }
                }

                return inClass != token.Negated;
            default:
                return false;
        }
    }
}
