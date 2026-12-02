namespace BeanCode.Harness.Core.Utils;

/// <summary>Cuts a text short for a host to show (a preview, a title) without splitting a character that takes two UTF-16 units, such as an emoji.</summary>
internal static class TextCut
{
    /// <summary>
    /// The first <paramref name="length"/> characters of <paramref name="text"/>, or one fewer when the cut would fall between the two
    /// halves of a surrogate pair, so the result never ends in half a character (a lone half is written as U+FFFD when a text is saved).
    /// </summary>
    public static string Head(string text, int length)
    {
        if (length >= text.Length)
        {
            return text;
        }

        if (length <= 0)
        {
            return string.Empty;
        }

        return text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }
}
