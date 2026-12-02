namespace BeanCode.Harness.Core.Utils;

/// <summary>
/// JavaScript-compatible string helpers (trap T-05). <c>String.prototype.trim</c> strips the Unicode
/// <c>White_Space</c> characters plus U+FEFF (BOM) and the line terminators, but not U+0085 (NEL) and not U+180E;
/// .NET's <see cref="char.IsWhiteSpace(char)"/> includes U+0085 and excludes U+FEFF, so it cannot be used.
/// </summary>
public static class JsCompat
{
    /// <summary>True for the characters JS <c>trim()</c> removes.</summary>
    public static bool IsJsWhiteSpace(char c) => c is
        (char)0x0009 or (char)0x000A or (char)0x000B or (char)0x000C or (char)0x000D // tab, LF, VT, FF, CR
        or (char)0x0020 or (char)0x00A0 or (char)0x1680 // space, NBSP, Ogham space mark
        or (>= (char)0x2000 and <= (char)0x200A) // en quad .. hair space
        or (char)0x2028 or (char)0x2029 or (char)0x202F or (char)0x205F or (char)0x3000 // LS, PS, NNBSP, MMSP, ideographic space
        or (char)0xFEFF; // BOM

    public static string Trim(string value) => TrimEnd(TrimStart(value));

    public static string TrimStart(string value)
    {
        var start = 0;
        while (start < value.Length && IsJsWhiteSpace(value[start]))
        {
            start++;
        }

        return start == 0 ? value : value[start..];
    }

    public static string TrimEnd(string value)
    {
        var end = value.Length;
        while (end > 0 && IsJsWhiteSpace(value[end - 1]))
        {
            end--;
        }

        return end == value.Length ? value : value[..end];
    }
}
