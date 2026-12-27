using System.Globalization;

namespace SysMon.Metrics;

/// <summary>Reads the timestamps of journal lines.</summary>
internal static class JournalTime
{
    /// <summary>The journal writes <c>2026-12-10T12:15:06+0000</c> (no colon in the offset); both forms are accepted.</summary>
    public static bool TryParse(string? text, out DateTimeOffset at)
    {
        at = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.Length > 5 && (s[^5] is '+' or '-') && char.IsAsciiDigit(s[^1]) && s[^3] != ':') s = s[..^2] + ":" + s[^2..];
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out at);
    }
}
