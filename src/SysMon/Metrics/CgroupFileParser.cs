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
