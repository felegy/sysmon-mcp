namespace SysMon.Metrics;

/// <summary>
/// One block device's cumulative counters: time spent doing I/O (field 10, io_ticks) and the weighted time spent doing
/// I/Os (field 11), both milliseconds.
/// </summary>
public sealed record DiskIoStat(string Name, long IoTicksMs, long WeightedMs = 0);

/// <summary>The io_ticks (and weighted I/O time) of every eligible block device at one moment.</summary>
public sealed record DiskIoSnapshot(
    DateTimeOffset At, IReadOnlyDictionary<string, long> TicksByDevice, IReadOnlyDictionary<string, long>? WeightedByDevice = null)
{
    /// <summary>
    /// Busiest device's utilisation (0..100) between two snapshots: delta(io_ticks ms) / delta(wall ms) * 100 per device
    /// present in both, clamped. A device whose counter went backwards (reset, wrap, device replaced) is skipped. Null
    /// if the window is not positive or no device has a usable delta. Taking the maximum (not the sum) means that
    /// stacked devices never double count (the reader already keeps only bottom-layer devices). Utilisation only says that something was in
    /// flight: a parallel device (NVMe) at 30% may still have a queue depth far below 1, see <see cref="Deepest"/>.
    /// </summary>
    public static double? Busiest(DiskIoSnapshot before, DiskIoSnapshot after) =>
        Max(before, after, b => b.TicksByDevice, a => a.TicksByDevice, 100);

    /// <summary>
    /// Deepest average queue depth of any device between two snapshots: delta(weighted ms) / delta(wall ms), not clamped
    /// (1.0 means one request in flight all the time). Same device handling as <see cref="Busiest"/>: backwards counters
    /// skipped, maximum over devices, null without a window or usable delta or without weighted counters.
    /// </summary>
    public static double? Deepest(DiskIoSnapshot before, DiskIoSnapshot after) =>
        Max(before, after, b => b.WeightedByDevice, a => a.WeightedByDevice, null);

    private static double? Max(
        DiskIoSnapshot before, DiskIoSnapshot after,
        Func<DiskIoSnapshot, IReadOnlyDictionary<string, long>?> pickBefore,
        Func<DiskIoSnapshot, IReadOnlyDictionary<string, long>?> pickAfter, double? percentCap)
    {
        var windowMs = (after.At - before.At).TotalMilliseconds;
        if (windowMs <= 0) return null;
        if (pickBefore(before) is not { } was || pickAfter(after) is not { } now) return null;

        double? max = null;
        foreach (var (name, value) in now)
        {
            if (!was.TryGetValue(name, out var prev) || value < prev) continue;
            var v = (value - prev) / windowMs;
            if (percentCap is { } cap) v = Math.Clamp(v * cap, 0, cap);
            if (max is null || v > max) max = v;
        }
        return max;
    }
}
