using System.Globalization;

namespace SysMon.Metrics;

public static class ZramParser
{
    /// <summary>
    /// Parses /sys/block/zramN/mm_stat (orig_data_size compr_data_size mem_used_total ...; older kernels
    /// have fewer columns) and the optional disksize. Null with fewer than 3 columns.
    /// </summary>
    public static ZramDevice? Parse(string name, string mmStat, string? diskSize)
    {
        Span<long> cols = stackalloc long[3];
        var n = 0;
        foreach (var range in mmStat.AsSpan().Split(' '))
        {
            var token = mmStat.AsSpan()[range];
            if (token.IsWhiteSpace()) continue;
            if (n < 3)
            {
                if (!long.TryParse(token.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out cols[n])) return null;
            }
            n++;
        }
        if (n < 3) return null;

        long disk = 0;
        if (diskSize is not null
            && long.TryParse(diskSize.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var d))
            disk = d;

        return new ZramDevice(name, disk, cols[0], cols[1], cols[2]);
    }
}
