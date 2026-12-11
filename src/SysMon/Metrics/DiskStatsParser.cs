using System.Globalization;

namespace SysMon.Metrics;

/// <summary>
/// Parses /proc/diskstats (Documentation/admin-guide/iostats.rst). A line is "major minor name" followed by the stats
/// fields; io_ticks (milliseconds the device had I/O in flight) is the 10th stats field, i.e. whitespace token 12
/// counting from 0, and right after it comes field 11, the weighted time spent doing I/Os (token 13; the sum over
/// requests of their time in flight, so delta/wall time is the average queue depth). Kernels append discard (4.18+) and flush (5.5+) fields: lines with 14, 18 or 20 tokens all carry
/// both at the same place. Short lines (old-style partition lines with 7 tokens) are skipped. Never throws.
/// </summary>
public static class DiskStatsParser
{
    private const int IoTicksToken = 12;
    private const int WeightedToken = 13;

    /// <summary>
    /// Every parsable device except zram, loop and ram disks (memory-backed or file-backed, not hardware). Partitions are
    /// not filtered here (the format does not tell them apart); <see cref="MetricsReader.DiskIo"/> keeps only names that
    /// exist in /sys/block, which lists whole disks only.
    /// </summary>
    public static IReadOnlyList<DiskIoStat> Parse(string text)
    {
        var result = new List<DiskIoStat>();
        foreach (var line in text.Split('\n'))
        {
            var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length <= WeightedToken) continue;

            var name = tokens[2];
            if (!IsSafeName(name) || IsVirtual(name)) continue;
            if (!long.TryParse(tokens[IoTicksToken], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)) continue;
            if (!long.TryParse(tokens[WeightedToken], NumberStyles.None, CultureInfo.InvariantCulture, out var weighted)) continue;
            result.Add(new DiskIoStat(name, ticks, weighted));
        }
        return result;
    }

    private static bool IsVirtual(string name) =>
        name.StartsWith("zram", StringComparison.Ordinal)
        || name.StartsWith("loop", StringComparison.Ordinal)
        || name.StartsWith("ram", StringComparison.Ordinal);

    // The name is later used as a /sys/block path segment: no separators, no dot names.
    private static bool IsSafeName(string name) =>
        name.Length is > 0 and <= 64 && name[0] != '.' && name.IndexOfAny(['/', '\\', '\0']) < 0;
}
