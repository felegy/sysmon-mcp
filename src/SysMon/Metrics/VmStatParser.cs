using System.Globalization;

namespace SysMon.Metrics;

public static class VmStatParser
{
    /// <summary>Returns the oom_kill counter from /proc/vmstat, or null if absent (kernels before 4.13) or malformed.</summary>
    public static long? ParseOomKill(string content)
    {
        foreach (var line in content.AsSpan().EnumerateLines())
        {
            if (!line.StartsWith("oom_kill ", StringComparison.Ordinal)) continue;
            return long.TryParse(line[9..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        return null;
    }
}
