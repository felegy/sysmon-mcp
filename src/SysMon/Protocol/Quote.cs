namespace SysMon.Protocol;

/// <summary>Text of a request that an error message repeats.</summary>
public static class Quote
{
    public const int MaxLength = 200;

    /// <summary>
    /// The start of <paramref name="text"/>. The answer waits in memory until the client has read it, and one character can take
    /// six bytes there ("\u003C"), so an error must not send a long request back.
    /// </summary>
    public static string Cut(string text)
    {
        if (text.Length <= MaxLength) return text;
        var end = char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return string.Concat(text.AsSpan(0, end), "…");
    }
}
