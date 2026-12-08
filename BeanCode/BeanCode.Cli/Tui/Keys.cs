using System.Text;

namespace BeanCode.Cli.Tui;

internal enum KeyKind
{
    Char, Enter, NewLine, Backspace, Delete, Left, Right, Up, Down, Home, End, PageUp, PageDown, Tab, ShiftTab, Escape, Paste,
    CtrlA, CtrlC, CtrlD, CtrlE, CtrlK, CtrlL, CtrlO, CtrlR, CtrlS, CtrlT, CtrlU, CtrlW, WordLeft, WordRight, DeleteWordBack, Unknown,
}

/// <summary>One key press, or a whole paste. <see cref="Text"/> is the typed character(s) for <see cref="KeyKind.Char"/> and the pasted text for <see cref="KeyKind.Paste"/>.</summary>
internal readonly record struct Key(KeyKind Kind, string Text = "")
{
    public override string ToString() => Kind == KeyKind.Char ? $"Char({Text})" : Kind == KeyKind.Paste ? $"Paste({Text.Length})" : Kind.ToString();
}

/// <summary>
/// Turns the bytes a terminal sends into <see cref="Key"/>s: UTF-8 text, control characters, CSI and SS3 sequences (arrows, Home/End,
/// modifiers, Shift+Tab, kitty's CSI u), Alt+key and bracketed paste. A lone ESC is ambiguous until more bytes come or time passes:
/// <see cref="Feed"/> keeps it, and <see cref="Flush"/> (called after a short pause) reports it as the Escape key.
/// </summary>
internal sealed class KeyParser
{
    const string PasteStart = "\x1b[200~";
    const string PasteEnd = "\x1b[201~";

    readonly StringBuilder _pending = new();
    readonly Decoder _utf8 = new UTF8Encoding(false).GetDecoder();
    StringBuilder? _paste;

    /// <summary>True while an incomplete escape sequence waits for more bytes.</summary>
    public bool HasPending => _pending.Length > 0 && _paste is null;

    public List<Key> Feed(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[_utf8.GetCharCount(bytes, flush: false)];
        _utf8.GetChars(bytes, chars, flush: false);
        return Feed(new string(chars));
    }

    public List<Key> Feed(string text)
    {
        _pending.Append(text);
        var keys = new List<Key>();
        Parse(keys, final: false);
        return keys;
    }

    /// <summary>Reports what is still pending: a lone ESC as Escape, an unfinished sequence as its characters.</summary>
    public List<Key> Flush()
    {
        var keys = new List<Key>();
        Parse(keys, final: true);
        return keys;
    }

    void Parse(List<Key> keys, bool final)
    {
        var s = _pending.ToString();
        var i = 0;
        var text = new StringBuilder();

        void EndText()
        {
            if (text.Length > 0)
            {
                keys.Add(new Key(KeyKind.Char, text.ToString()));
                text.Clear();
            }
        }

        while (i < s.Length)
        {
            if (_paste is not null)
            {
                var end = s.IndexOf(PasteEnd, i, StringComparison.Ordinal);
                if (end < 0)
                {
                    // Keep a possible partial end marker for the next chunk.
                    var keep = PartialSuffix(s, i, PasteEnd);
                    _paste.Append(s, i, s.Length - i - keep);
                    i = s.Length - keep;
                    break;
                }
                _paste.Append(s, i, end - i);
                keys.Add(new Key(KeyKind.Paste, _paste.ToString().Replace("\r\n", "\n").Replace('\r', '\n')));
                _paste = null;
                i = end + PasteEnd.Length;
                continue;
            }

            var c = s[i];
            if (c == '\x1b')
            {
                if (string.CompareOrdinal(s, i, PasteStart, 0, PasteStart.Length) == 0)
                {
                    EndText();
                    _paste = new StringBuilder();
                    i += PasteStart.Length;
                    continue;
                }
                var (key, used) = Escape(s, i, final);
                if (used == 0)
                    break; // wait for more bytes
                EndText();
                keys.Add(key);
                i += used;
                continue;
            }
            if (c < 0x20 || c == 0x7f)
            {
                EndText();
                keys.Add(Control(c));
                i++;
                continue;
            }
            text.Append(c);
            i++;
        }
        EndText();
        _pending.Remove(0, i);
    }

    static int PartialSuffix(string s, int from, string marker)
    {
        for (var n = Math.Min(marker.Length - 1, s.Length - from); n > 0; n--)
            if (string.CompareOrdinal(s, s.Length - n, marker, 0, n) == 0)
                return n;
        return 0;
    }

    static Key Control(char c) => c switch
    {
        '\r' => new Key(KeyKind.Enter),
        '\n' => new Key(KeyKind.NewLine),
        '\t' => new Key(KeyKind.Tab),
        '\x7f' or '\b' => new Key(KeyKind.Backspace),
        '\x01' => new Key(KeyKind.CtrlA),
        '\x02' => new Key(KeyKind.Left),
        '\x03' => new Key(KeyKind.CtrlC),
        '\x04' => new Key(KeyKind.CtrlD),
        '\x05' => new Key(KeyKind.CtrlE),
        '\x06' => new Key(KeyKind.Right),
        '\x0b' => new Key(KeyKind.CtrlK),
        '\x0c' => new Key(KeyKind.CtrlL),
        '\x0e' => new Key(KeyKind.Down),
        '\x0f' => new Key(KeyKind.CtrlO),
        '\x10' => new Key(KeyKind.Up),
        '\x12' => new Key(KeyKind.CtrlR),
        '\x13' => new Key(KeyKind.CtrlS),
        '\x14' => new Key(KeyKind.CtrlT),
        '\x15' => new Key(KeyKind.CtrlU),
        '\x17' => new Key(KeyKind.CtrlW),
        _ => new Key(KeyKind.Unknown),
    };

    /// <summary>The key of the escape sequence at <paramref name="i"/> and its length; length 0 means the sequence is not complete yet.</summary>
    static (Key Key, int Used) Escape(string s, int i, bool final)
    {
        if (i + 1 >= s.Length)
            return final ? (new Key(KeyKind.Escape), 1) : (default, 0);
        var next = s[i + 1];
        if (next == '[')
        {
            var j = i + 2;
            while (j < s.Length && s[j] is >= ' ' and <= '?')
                j++;
            if (j >= s.Length)
                return final ? (new Key(KeyKind.Escape), 1) : (default, 0);
            var parameters = s[(i + 2)..j];
            return (Csi(parameters, s[j]), j - i + 1);
        }
        if (next == ']' && i + 2 < s.Length && char.IsAsciiDigit(s[i + 2]))
        {
            // An OSC string the terminal sent (its answer about its colors, ended by BEL or ESC \): not a key.
            for (var j = i + 2; j < s.Length && j - i < 512; j++)
            {
                if (s[j] == '\x07')
                    return (new Key(KeyKind.Unknown), j - i + 1);
                if (s[j] == '\x1b' && j + 1 < s.Length && s[j + 1] == '\\')
                    return (new Key(KeyKind.Unknown), j - i + 2);
            }
            if (!final && s.Length - i < 512)
                return (default, 0);
            return (new Key(KeyKind.Unknown), 2);
        }
        if (next == 'O')
        {
            if (i + 2 >= s.Length)
                return final ? (new Key(KeyKind.Escape), 1) : (default, 0);
            var key = s[i + 2] switch
            {
                'A' => KeyKind.Up,
                'B' => KeyKind.Down,
                'C' => KeyKind.Right,
                'D' => KeyKind.Left,
                'H' => KeyKind.Home,
                'F' => KeyKind.End,
                'M' => KeyKind.Enter,
                _ => KeyKind.Unknown,
            };
            return (new Key(key), 3);
        }
        // Alt (Option) + key
        var alt = next switch
        {
            '\r' or '\n' => new Key(KeyKind.NewLine),
            '\x7f' or '\b' => new Key(KeyKind.DeleteWordBack),
            'b' or 'B' => new Key(KeyKind.WordLeft),
            'f' or 'F' => new Key(KeyKind.WordRight),
            '\x1b' => new Key(KeyKind.Escape),
            _ => new Key(KeyKind.Unknown),
        };
        if (next == '\x1b')
            return (alt, 1); // ESC ESC: report the first; the second is parsed next
        return (alt, 2);
    }

    static Key Csi(string parameters, char final)
    {
        var parts = parameters.Split(';');
        var modifier = parts.Length > 1 && int.TryParse(parts[1], out var m) ? m - 1 : 0; // bit 0 shift, 1 alt, 2 ctrl
        var shift = (modifier & 1) != 0;
        var altOrCtrl = (modifier & 6) != 0;
        switch (final)
        {
            case 'A': return new Key(KeyKind.Up);
            case 'B': return new Key(KeyKind.Down);
            case 'C': return new Key(altOrCtrl ? KeyKind.WordRight : KeyKind.Right);
            case 'D': return new Key(altOrCtrl ? KeyKind.WordLeft : KeyKind.Left);
            case 'H': return new Key(KeyKind.Home);
            case 'F': return new Key(KeyKind.End);
            case 'Z': return new Key(KeyKind.ShiftTab);
            case 'u':
                // kitty keyboard protocol / CSI u: 13 is Enter, 27 Escape, 9 Tab, 127 Backspace.
                return (int.TryParse(parts[0], out var code) ? code : 0) switch
                {
                    13 => new Key(shift || altOrCtrl ? KeyKind.NewLine : KeyKind.Enter),
                    27 => new Key(KeyKind.Escape),
                    9 => new Key(shift ? KeyKind.ShiftTab : KeyKind.Tab),
                    127 => new Key(altOrCtrl ? KeyKind.DeleteWordBack : KeyKind.Backspace),
                    _ => new Key(KeyKind.Unknown),
                };
            case '~':
                return parts[0] switch
                {
                    "1" or "7" => new Key(KeyKind.Home),
                    "4" or "8" => new Key(KeyKind.End),
                    "3" => new Key(KeyKind.Delete),
                    "5" => new Key(KeyKind.PageUp),
                    "6" => new Key(KeyKind.PageDown),
                    // xterm modifyOtherKeys: CSI 27;mod;13~ is a modified Enter.
                    "27" when parts.Length > 2 && parts[2] == "13" => new Key(KeyKind.NewLine),
                    _ => new Key(KeyKind.Unknown),
                };
            default:
                return new Key(KeyKind.Unknown); // focus events, mouse, cursor reports
        }
    }
}
