using System.Text;

namespace SysMon.Protocol;

public static class HeaderValues
{
    private const string Prefix = "=?base64?";
    private const string Suffix = "?=";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// Decodes the <c>=?base64?...?=</c> sentinel (lowercase markers, case-sensitive). A value that is not a sentinel
    /// is returned unchanged; a sentinel whose payload is not valid base64 of valid UTF-8 returns null. Never throws.
    /// </summary>
    public static string? Decode(string raw)
    {
        if (raw.Length < Prefix.Length + Suffix.Length
            || !raw.StartsWith(Prefix, StringComparison.Ordinal)
            || !raw.EndsWith(Suffix, StringComparison.Ordinal))
            return raw;

        var inner = raw.AsSpan(Prefix.Length, raw.Length - Prefix.Length - Suffix.Length);
        foreach (var c in inner)
            if (char.IsWhiteSpace(c)) return null;

        try
        {
            var bytes = new byte[inner.Length];
            return Convert.TryFromBase64Chars(inner, bytes, out var written)
                ? StrictUtf8.GetString(bytes, 0, written)
                : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
