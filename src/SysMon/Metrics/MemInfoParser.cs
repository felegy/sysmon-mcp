using System.Globalization;

namespace SysMon.Metrics;

public static class MemInfoParser
{
    /// <summary>Parses /proc/meminfo (values in kB). Null if MemTotal/MemAvailable are missing or MemTotal is 0.</summary>
    public static MemInfo? Parse(string content)
    {
        long? total = null, available = null;
        long swapTotal = 0, swapFree = 0;

        foreach (var line in content.AsSpan().EnumerateLines())
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon];
            if (key is not ("MemTotal" or "MemAvailable" or "SwapTotal" or "SwapFree")) continue;

            var rest = line[(colon + 1)..].Trim();
            var space = rest.IndexOf(' ');
            var number = space < 0 ? rest : rest[..space];
            if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var kb)) continue;
            var bytes = kb * 1024;

            if (key is "MemTotal") total = bytes;
            else if (key is "MemAvailable") available = bytes;
            else if (key is "SwapTotal") swapTotal = bytes;
            else swapFree = bytes;
        }

        if (total is null or 0 || available is null) return null;
        return new MemInfo(total.Value, available.Value, swapTotal, swapFree);
    }
}
