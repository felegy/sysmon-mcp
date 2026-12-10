using System.Globalization;

namespace SysMon.Metrics;

public static class PsiParser
{
    /// <summary>Parses /proc/pressure/*. Lines with bad fields are skipped; null if no line is usable.</summary>
    public static PsiResource? Parse(string content)
    {
        PsiLine? some = null, full = null;

        foreach (var line in content.AsSpan().EnumerateLines())
        {
            var text = line.Trim();
            if (text.StartsWith("some ", StringComparison.Ordinal))
                some = ParseLine(text[5..]) ?? some;
            else if (text.StartsWith("full ", StringComparison.Ordinal))
                full = ParseLine(text[5..]) ?? full;
        }

        return some is null && full is null ? null : new PsiResource(some, full);
    }

    private static PsiLine? ParseLine(ReadOnlySpan<char> fields)
    {
        double? a10 = null, a60 = null, a300 = null;
        long? total = null;

        foreach (var range in fields.Split(' '))
        {
            var token = fields[range];
            var eq = token.IndexOf('=');
            if (eq <= 0) continue;
            var key = token[..eq];
            var value = token[(eq + 1)..];

            if (key is "total")
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var t)) return null;
                total = t;
            }
            else if (key is "avg10" or "avg60" or "avg300")
            {
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    || !double.IsFinite(d)) return null;
                if (key is "avg10") a10 = d;
                else if (key is "avg60") a60 = d;
                else a300 = d;
            }
        }

        return a10 is null || a60 is null || a300 is null || total is null
            ? null
            : new PsiLine(a10.Value, a60.Value, a300.Value, total.Value);
    }
}
