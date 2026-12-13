namespace SysMon.Metrics;

/// <summary>
/// The last known <c>memory.max</c> and <c>memory.peak</c> per cgroup path, fed by the container observations. A
/// container started with <c>--rm</c> is gone when the kernel's OOM line is read, so this is where its limit is looked up.
/// Bounded: at most <see cref="Capacity"/> paths, the least recently observed go first. Thread-safe.
/// </summary>
public sealed class CgroupLimitCache
{
    public const int Capacity = 256;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (long? Max, long? Peak, DateTimeOffset At)> _map = new(StringComparer.Ordinal);

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public void Observe(DateTimeOffset at, IEnumerable<ContainerUsage> rows)
    {
        lock (_gate)
        {
            foreach (var r in rows)
            {
                if (r.MemoryMaxBytes is null && r.MemoryPeakBytes is null) continue;
                _map.TryGetValue(r.Cgroup, out var old);
                // memory.peak only grows within one cgroup; a path reused by a new cgroup starts over, which the limit tells apart poorly, so keep the max.
                var peak = old.Peak is { } p && r.MemoryPeakBytes is { } q ? Math.Max(p, q) : r.MemoryPeakBytes ?? old.Peak;
                _map[r.Cgroup] = (r.MemoryMaxBytes ?? old.Max, peak, at);
            }

            while (_map.Count > Capacity)
            {
                var oldest = _map.MinBy(kv => kv.Value.At);
                _map.Remove(oldest.Key);
            }
        }
    }

    /// <summary>What was last seen of a cgroup path; null if never.</summary>
    public (long? MaxBytes, long? PeakBytes)? Get(string path)
    {
        lock (_gate) return _map.TryGetValue(path, out var v) ? (v.Max, v.Peak) : null;
    }
}
