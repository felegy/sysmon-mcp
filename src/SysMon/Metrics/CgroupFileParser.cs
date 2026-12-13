using System.Globalization;

namespace SysMon.Metrics;

/// <summary>Parsers for the small cgroup v2 files. They never throw; anything unusable gives null.</summary>
public static class CgroupFileParser
{
    /// <summary>A file holding one non-negative integer (memory.current, pids.current). "max" or garbage gives null.</summary>
    public static long? Counter(string? content) =>
        content is not null && long.TryParse(content.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;

    /// <summary>The value of "key value" in a flat keyed file (memory.events, cpu.stat), or null.</summary>
    public static long? Keyed(string? content, string key)
    {
        if (content is null) return null;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            var sp = line.IndexOf(' ');
            if (sp <= 0 || !line[..sp].SequenceEqual(key)) continue;
            return long.TryParse(line[(sp + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        return null;
    }

    /// <summary>cpu.max "&lt;quota|max&gt; &lt;period&gt;" as cores (quota / period). "max", a zero period or garbage gives null.</summary>
    public static double? CpuMaxCores(string? content)
    {
        if (content is null) return null;
        var parts = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2) return null;
        // a lone quota means the default period of 100000 us (the kernel always prints both)
        var period = 100000L;
        if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota)) return null;
        if (parts.Length == 2 && !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out period)) return null;
        return period > 0 ? (double)quota / period : null;
    }

    /// <summary>Sums rbytes= and wbytes= over all lines of io.stat. A sum is null if lines exist but none carried the field.
    /// Readable but empty content (a cgroup that has done no IO yet) is (0, 0); a missing file (null) is (null, null).</summary>
    public static (long? ReadBytes, long? WriteBytes) IoBytes(string? content)
    {
        if (content is null) return (null, null);
        if (content.AsSpan().Trim().IsEmpty) return (0, 0);
        long? read = null, write = null;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            foreach (var range in raw.Split(' '))
            {
                var token = raw[range];
                if (token.StartsWith("rbytes=", StringComparison.Ordinal) && TryValue(token, out var r)) read = (read ?? 0) + r;
                else if (token.StartsWith("wbytes=", StringComparison.Ordinal) && TryValue(token, out var w)) write = (write ?? 0) + w;
            }
        }
        return (read, write);
    }

    /// <summary>The first PID of a cgroup.procs file, or null if it is empty or malformed.</summary>
    public static int? FirstPid(string? content)
    {
        if (content is null) return null;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty) continue;
            return int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0 ? pid : null;
        }
        return null;
    }

    private static bool TryValue(ReadOnlySpan<char> token, out long value) =>
        long.TryParse(token[(token.IndexOf('=') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
