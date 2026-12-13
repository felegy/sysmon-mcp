using System.Globalization;

namespace SysMon.Metrics;

public static class ServerMemoryParser
{
    /// <summary>Parses VmRSS and VmHWM (kB) of /proc/self/status. Null when VmRSS is missing; a missing VmHWM falls back to VmRSS.</summary>
    public static ServerMemory? Parse(string content)
    {
        long? rss = null, hwm = null;
        foreach (var line in content.AsSpan().EnumerateLines())
        {
            if (line.StartsWith("VmRSS:", StringComparison.Ordinal)) rss = Kb(line[6..]);
            else if (line.StartsWith("VmHWM:", StringComparison.Ordinal)) hwm = Kb(line[6..]);
        }
        return rss is { } r ? new ServerMemory(r, Math.Max(hwm ?? r, r)) : null;
    }

    private static long? Kb(ReadOnlySpan<char> rest)
    {
        rest = rest.Trim();
        var space = rest.IndexOf(' ');
        var number = space < 0 ? rest : rest[..space];
        return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var kb) ? kb * 1024 : null;
    }
}
