using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// Called by the monitor on each tick. Reads the cgroup tree at most about once per <see cref="MinInterval"/> (1 s: with
/// the default 1 s tick that is every tick, with a faster tick every n-th one), feeds the rate tracker and the
/// per-container peaks. Never throws.
/// </summary>
public sealed class ContainerWatcher(MetricsReader reader, TimeSpan tickInterval, ContainerPeaks peaks, CgroupLimitCache? limits = null,
    DroppedErrors? dropped = null)
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    private DateTimeOffset? _last;
    private Dictionary<string, long> _lastPeak = [];
    private bool _primed;

    public ContainerRateTracker Tracker { get; } = new();

    /// <summary>How old the tracker's newest rates may be to still count as fresh: three observation intervals.</summary>
    public TimeSpan FreshFor => 3 * (tickInterval > MinInterval ? tickInterval : MinInterval);

    /// <summary>
    /// The memory to record for this tick: the larger of the sampled memory.current and the cgroup's own memory.peak, so a
    /// short allocation between two ticks is not missed. memory.peak counts from the creation of the cgroup, so it is used
    /// only when it is new information: for a container first seen after the watcher's first observation (it was created
    /// since), or when it grew since the previous observation. Otherwise (an old peak, no memory.peak) just the sample.
    /// </summary>
    private long? WindowMemory(ContainerUsage r)
    {
        if (r.MemoryPeakBytes is not { } peak) return r.MemoryCurrentBytes;
        var fresh = _primed && (!_lastPeak.TryGetValue(r.Id, out var before) || peak > before);
        if (!fresh) return r.MemoryCurrentBytes;
        return Math.Max(peak, r.MemoryCurrentBytes ?? 0);
    }

    public void Observe(DateTimeOffset at)
    {
        try
        {
            if (_last is { } l && at >= l && at - l < MinInterval * 0.9) return;
            _last = at;
            var rows = reader.Containers().Containers;
            var rates = Tracker.Observe(at, rows);
            limits?.Observe(at, rows);
            var peakNow = new Dictionary<string, long>();
            foreach (var r in rows.OrderByDescending(r => r.MemoryCurrentBytes ?? -1).Take(ContainerRateTracker.MaxTracked))
            {
                if (r.MemoryPeakBytes is { } kp) peakNow[r.Id] = kp;
                peaks.Record(at, r.Id, r.Kind, r.Runtime, WindowMemory(r), rates.TryGetValue(r.Id, out var rate) ? rate.CpuPct : null, rates.GetValueOrDefault(r.Id)?.TotalIoMibPerSec);
            }

            _lastPeak = peakNow;
            _primed = true;
        }
        catch (Exception e)
        {
            // best effort: container data must never disturb the health tick
            dropped?.Report("container_rates", e);
        }
    }
}
