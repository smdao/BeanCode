using System.Text;
using System.Text.Json.Nodes;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// A conservative, hand-written repairer for JSON that was cut off mid-stream (plan D-03, A-04). It stands in for
/// the <c>jsonrepair</c> npm package that upstream's <c>safeJsonParse</c> falls back to
/// (<c>utils/safeJsonParse.ts:19-44</c>) and covers only the truncation shapes:
/// <list type="bullet">
/// <item>an unterminated string is closed (a dangling <c>\</c> or partial <c>\uXX</c> escape is dropped);</item>
/// <item>unbalanced <c>{</c> / <c>[</c> are closed;</item>
/// <item>a trailing comma is dropped;</item>
/// <item>a dangling object key, a key with <c>:</c> but no value, or an unterminated key is dropped with its member;</item>
/// <item>a partially typed literal or number at the end (<c>tru</c>, <c>-</c>, <c>1.</c>, <c>1e</c>) is dropped with its
/// member or array element.</item>
/// </list>
/// Everything else (single quotes, comments, unquoted keys, Python literals, raw control characters in strings,
/// trailing garbage) is <b>not</b> repaired and returns <c>false</c>: the caller falls back to <c>{}</c>.
/// It never invents a value. Safe on arbitrary input: it does not throw and its nesting depth is bounded
/// (<see cref="SafeJson.MaxDepth"/>, iterative, no recursion).
/// </summary>
public static class JsonRepair
{
    private enum State
    {
        Value,
        ArrayFirst,
        ArrayAfterValue,
        ArrayAfterComma,
        ObjectFirst,
        ObjectAfterComma,
        ObjectAfterKey,
        ObjectAfterColon,
        ObjectAfterValue,
        Done,
    }

    private enum StringStatus
    {
        Terminated,
        EndOfInput,
        Invalid,
    }

    private sealed class Frame
    {
        public JsonObject? Object;

        public JsonArray? Array;

        public string? PendingKey;
    }

    // TODO(port): S-72 jsonrepair parity (single quotes, comments, unquoted keys, Python literals, NDJSON, raw control characters in strings, inserting null for a missing value) — skipped because only the conservative truncation-repair subset is ported (D-03)
    /// <summary>
    /// Repairs <paramref name="text"/>. Returns <c>true</c> with the repaired document, or <c>false</c> when the
    /// text is not a truncation of valid JSON (including empty input). Valid input is also accepted unchanged.
    /// </summary>
    public static bool TryRepair(string text, out JsonNode? repaired)
    {
        repaired = null;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            return Run(text, out repaired);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or System.Text.Json.JsonException)
        {
            // Defensive: node construction on pathological input must never escape to the caller.
            repaired = null;
            return false;
        }
    }

    private static bool Run(string text, out JsonNode? repaired)
    {
        repaired = null;
        var stack = new List<Frame>();
        JsonNode? root = null;
        var rootAttached = false;
        var state = State.Value;
        var i = 0;
        var n = text.Length;

        while (true)
        {
            while (i < n && text[i] is ' ' or '\t' or '\n' or '\r')
            {
                i++;
            }

            if (i >= n)
            {
                break; // end of input: unwind below
            }

            var c = text[i];
            if (state == State.Done)
            {
                return false; // trailing garbage after the root value
            }

            switch (state)
            {
                case State.Value:
                case State.ArrayFirst:
                case State.ArrayAfterComma:
                case State.ObjectAfterColon:
                {
                    // Closers that finish an empty / trailing-comma / valueless position.
                    if (c == ']' && state is State.ArrayFirst or State.ArrayAfterComma)
                    {
                        Pop();
                        i++;
                        continue;
                    }

                    if (state == State.ObjectAfterColon && c is '}' or ',')
                    {
                        // `"key": }` or `"key": ,` — the member has no value: drop it.
                        var frame = stack[^1];
                        frame.PendingKey = null;
                        state = State.ObjectAfterValue;
                        continue;
                    }

                    if (c == '{')
                    {
                        if (stack.Count >= SafeJson.MaxDepth)
                        {
                            return false;
                        }

                        Attach(new JsonObject(), push: true);
                        i++;
                        state = State.ObjectFirst;
                        continue;
                    }

                    if (c == '[')
                    {
                        if (stack.Count >= SafeJson.MaxDepth)
                        {
                            return false;
                        }

                        Attach(new JsonArray(), push: true);
                        i++;
                        state = State.ArrayFirst;
                        continue;
                    }

                    if (c == '"')
                    {
                        i++;
                        var status = ReadString(text, ref i, out var value);
                        if (status == StringStatus.Invalid)
                        {
                            return false;
                        }

                        // An unterminated string value is closed and kept (the caller's truncation guard marks the
                        // arguments incomplete); the loop ends at the end of input.
                        Attach(JsonValue.Create(value), push: false);
                        continue;
                    }

                    if (c is '-' or (>= '0' and <= '9'))
                    {
                        var start = i;
                        while (i < n && text[i] is '-' or '+' or '.' or 'e' or 'E' or (>= '0' and <= '9'))
                        {
                            i++;
                        }

                        var token = text.Substring(start, i - start);
                        if (IsValidNumber(token))
                        {
                            Attach(ParseNumber(token), push: false);
                            continue;
                        }

                        if (i >= n && IsNumberPrefix(token))
                        {
                            continue; // partially typed number at the end: dropped (the member is never attached)
                        }

                        return false;
                    }

                    if (c is 't' or 'f' or 'n')
                    {
                        var start = i;
                        while (i < n && text[i] is >= 'a' and <= 'z')
                        {
                            i++;
                        }

                        var token = text.Substring(start, i - start);
                        switch (token)
                        {
                            case "true":
                                Attach(JsonValue.Create(true), push: false);
                                continue;
                            case "false":
                                Attach(JsonValue.Create(false), push: false);
                                continue;
                            case "null":
                                Attach(null, push: false);
                                continue;
                        }

                        if (i >= n && ("true".StartsWith(token, StringComparison.Ordinal)
                                       || "false".StartsWith(token, StringComparison.Ordinal)
                                       || "null".StartsWith(token, StringComparison.Ordinal)))
                        {
                            continue; // partially typed literal at the end: dropped
                        }

                        return false;
                    }

                    return false;
                }

                case State.ArrayAfterValue:
                    if (c == ',')
                    {
                        i++;
                        state = State.ArrayAfterComma;
                        continue;
                    }

                    if (c == ']')
                    {
                        Pop();
                        i++;
                        continue;
                    }

                    return false;

                case State.ObjectFirst:
                case State.ObjectAfterComma:
                    if (c == '}')
                    {
                        Pop();
                        i++;
                        continue;
                    }

                    if (c == '"')
                    {
                        i++;
                        var status = ReadString(text, ref i, out var key);
                        if (status == StringStatus.Invalid)
                        {
                            return false;
                        }

                        if (status == StringStatus.Terminated)
                        {
                            stack[^1].PendingKey = key;
                            state = State.ObjectAfterKey;
                        }

                        // An unterminated key is dropped; the loop ends at the end of input.
                        continue;
                    }

                    return false;

                case State.ObjectAfterKey:
                    if (c == ':')
                    {
                        i++;
                        state = State.ObjectAfterColon;
                        continue;
                    }

                    return false;

                case State.ObjectAfterValue:
                    if (c == ',')
                    {
                        i++;
                        state = State.ObjectAfterComma;
                        continue;
                    }

                    if (c == '}')
                    {
                        Pop();
                        i++;
                        continue;
                    }

                    return false;

                default:
                    return false;
            }
        }

        // End of input. Nothing partial was ever attached, so unwinding the open containers closes them.
        if (!rootAttached)
        {
            return false;
        }

        repaired = root;
        return true;

        void Attach(JsonNode? node, bool push)
        {
            if (stack.Count == 0)
            {
                root = node;
                rootAttached = true;
                state = State.Done;
            }
            else
            {
                var frame = stack[^1];
                if (frame.Array is not null)
                {
                    frame.Array.Add(node);
                    state = State.ArrayAfterValue;
                }
                else
                {
                    frame.Object![frame.PendingKey!] = node; // last duplicate key wins, like JS
                    frame.PendingKey = null;
                    state = State.ObjectAfterValue;
                }
            }

            if (push)
            {
                stack.Add(node is JsonObject obj ? new Frame { Object = obj } : new Frame { Array = (JsonArray)node! });
            }
        }

        void Pop()
        {
            stack.RemoveAt(stack.Count - 1);
            if (stack.Count == 0)
            {
                state = State.Done;
            }
            else
            {
                state = stack[^1].Array is not null ? State.ArrayAfterValue : State.ObjectAfterValue;
            }
        }
    }

    /// <summary>
    /// Reads a string body (the opening quote is consumed). <see cref="StringStatus.EndOfInput"/> means the text ended
    /// inside the string; the value then holds what was read (a dangling escape dropped).
    /// </summary>
    private static StringStatus ReadString(string text, ref int i, out string value)
    {
        var sb = new StringBuilder();
        var n = text.Length;
        while (i < n)
        {
            var c = text[i];
            if (c == '"')
            {
                i++;
                value = Sanitize(sb);
                return StringStatus.Terminated;
            }

            if (c < 0x20)
            {
                value = string.Empty;
                return StringStatus.Invalid; // raw control character: not repaired (strict JSON rejects it)
            }

            if (c != '\\')
            {
                sb.Append(c);
                i++;
                continue;
            }

            if (i + 1 >= n)
            {
                i = n; // dangling backslash at the end: dropped
                break;
            }

            var escape = text[i + 1];
            switch (escape)
            {
                case '"': sb.Append('"'); i += 2; break;
                case '\\': sb.Append('\\'); i += 2; break;
                case '/': sb.Append('/'); i += 2; break;
                case 'b': sb.Append('\b'); i += 2; break;
                case 'f': sb.Append('\f'); i += 2; break;
                case 'n': sb.Append('\n'); i += 2; break;
                case 'r': sb.Append('\r'); i += 2; break;
                case 't': sb.Append('\t'); i += 2; break;
                case 'u':
                {
                    var available = Math.Min(4, n - (i + 2));
                    var code = 0;
                    for (var k = 0; k < available; k++)
                    {
                        var digit = HexValue(text[i + 2 + k]);
                        if (digit < 0)
                        {
                            value = string.Empty;
                            return StringStatus.Invalid;
                        }

                        code = (code * 16) + digit;
                    }

                    if (available < 4)
                    {
                        i = n; // partial \u escape at the end: dropped
                        value = Sanitize(sb);
                        return StringStatus.EndOfInput;
                    }

                    sb.Append((char)code);
                    i += 6;
                    break;
                }

                default:
                    value = string.Empty;
                    return StringStatus.Invalid;
            }
        }

        value = Sanitize(sb);
        return StringStatus.EndOfInput;
    }

    // A lone surrogate cannot be written back as UTF-8; replace it (the strict parser rejects such input instead).
    private static string Sanitize(StringBuilder sb)
    {
        var text = sb.ToString();
        StringBuilder? fixedText = null;
        for (var k = 0; k < text.Length; k++)
        {
            var c = text[k];
            var valid = true;
            if (char.IsHighSurrogate(c))
            {
                if (k + 1 < text.Length && char.IsLowSurrogate(text[k + 1]))
                {
                    fixedText?.Append(c).Append(text[k + 1]);
                    k++;
                    continue;
                }

                valid = false;
            }
            else if (char.IsLowSurrogate(c))
            {
                valid = false;
            }

            if (valid)
            {
                fixedText?.Append(c);
            }
            else
            {
                fixedText ??= new StringBuilder(text, 0, k, text.Length);
                fixedText.Append('�');
            }
        }

        return fixedText?.ToString() ?? text;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    /// <summary>The JSON number grammar: <c>-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?</c>.</summary>
    private static bool IsValidNumber(string token) => Match(token, out var complete) && complete;

    /// <summary>True when <paramref name="token"/> could become a valid number by appending characters.</summary>
    private static bool IsNumberPrefix(string token) => Match(token, out _);

    // A tiny matcher: returns true when the token is a (possibly incomplete) number; `complete` says whether it is
    // already a whole valid number.
    private static bool Match(string token, out bool complete)
    {
        complete = false;
        var p = 0;
        var n = token.Length;
        if (p < n && token[p] == '-')
        {
            p++;
        }

        if (p == n)
        {
            return n > 0; // "-"
        }

        if (token[p] == '0')
        {
            p++;
        }
        else if (token[p] is >= '1' and <= '9')
        {
            while (p < n && token[p] is >= '0' and <= '9')
            {
                p++;
            }
        }
        else
        {
            return false;
        }

        if (p == n)
        {
            complete = true;
            return true;
        }

        if (token[p] == '.')
        {
            p++;
            var digits = 0;
            while (p < n && token[p] is >= '0' and <= '9')
            {
                p++;
                digits++;
            }

            if (p == n)
            {
                complete = digits > 0;
                return true;
            }

            if (digits == 0)
            {
                return false;
            }
        }

        if (token[p] is 'e' or 'E')
        {
            p++;
            if (p < n && token[p] is '+' or '-')
            {
                p++;
            }

            var digits = 0;
            while (p < n && token[p] is >= '0' and <= '9')
            {
                p++;
                digits++;
            }

            if (p == n)
            {
                complete = digits > 0;
                return true;
            }

            return false;
        }

        return false;
    }

    private static JsonNode? ParseNumber(string token) =>
        SafeJson.TryParse(token, out var node) ? node : null;
}
