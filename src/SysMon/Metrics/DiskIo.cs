namespace SysMon.Metrics;

/// <summary>One block device's cumulative time spent doing I/O (field 10 of the stats, milliseconds).</summary>
public sealed record DiskIoStat(string Name, long IoTicksMs);

/// <summary>The io_ticks of every eligible block device at one moment.</summary>
public sealed record DiskIoSnapshot(DateTimeOffset At, IReadOnlyDictionary<string, long> TicksByDevice)
{
    /// <summary>
    /// Busiest device's utilisation (0..100) between two snapshots: delta(io_ticks ms) / delta(wall ms) * 100 per device
    /// present in both, clamped. A device whose counter went backwards (reset, wrap, device replaced) is skipped. Null
    /// if the window is not positive or no device has a usable delta. Taking the maximum (not the sum) means that
    /// stacked devices (dm-crypt on nvme, md on sda) never double count.
    /// </summary>
    public static double? Busiest(DiskIoSnapshot before, DiskIoSnapshot after)
    {
        var windowMs = (after.At - before.At).TotalMilliseconds;
        if (windowMs <= 0) return null;

        double? max = null;
        foreach (var (name, ticks) in after.TicksByDevice)
        {
            if (!before.TicksByDevice.TryGetValue(name, out var prev) || ticks < prev) continue;
            var pct = Math.Clamp((ticks - prev) / windowMs * 100, 0, 100);
            if (max is null || pct > max) max = pct;
        }
        return max;
    }
}
