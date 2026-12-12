using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// Called by the monitor on each tick. Reads the cgroup tree at most about once per <see cref="MinInterval"/> (1 s: with
/// the default 1 s tick that is every tick, with a faster tick every n-th one), feeds the rate tracker and the
/// per-container peaks. Never throws.
/// </summary>
public sealed class ContainerWatcher(MetricsReader reader, TimeSpan tickInterval, ContainerPeaks peaks)
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    private DateTimeOffset? _last;

    public ContainerRateTracker Tracker { get; } = new();

    /// <summary>How old the tracker's newest rates may be to still count as fresh: three observation intervals.</summary>
    public TimeSpan FreshFor => 3 * (tickInterval > MinInterval ? tickInterval : MinInterval);

    public void Observe(DateTimeOffset at)
    {
        try
        {
            if (_last is { } l && at >= l && at - l < MinInterval * 0.9) return;
            _last = at;
            var rows = reader.Containers().Containers;
            var rates = Tracker.Observe(at, rows);
            foreach (var r in rows.OrderByDescending(r => r.MemoryCurrentBytes ?? -1).Take(ContainerRateTracker.MaxTracked))
                peaks.Record(at, r.Id, r.Kind, r.Runtime, r.MemoryCurrentBytes, rates.TryGetValue(r.Id, out var rate) ? rate.CpuPct : null, rates.GetValueOrDefault(r.Id)?.TotalIoMibPerSec);
        }
        catch (Exception)
        {
            // best effort: container data must never disturb the health tick
        }
    }
}
