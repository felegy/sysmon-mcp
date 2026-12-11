using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// Reads one <see cref="Sample"/>. Memory and PSI are read on every call. The disk list (mountinfo plus statvfs) is
/// costly next to a 1 s tick, so it is cached and refreshed at most every <c>diskRefresh</c> (default 10 s), unless a
/// caller asks for fresh data. Thread-safe: the monitor thread and tool calls share one instance.
/// </summary>
public sealed class Sampler(MetricsReader reader, TimeProvider time, TimeSpan? diskRefresh = null)
{
    public static readonly TimeSpan DefaultDiskRefresh = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _period = diskRefresh ?? DefaultDiskRefresh;
    private readonly Lock _lock = new();
    private IReadOnlyList<DiskMount>? _disks;
    private DateTimeOffset _disksAt;

    public Sample Take() => Take(freshDisks: false);

    public Sample Take(bool freshDisks)
    {
        var now = time.GetUtcNow();
        return new Sample(now, reader.Memory(), reader.MemoryPressure(), reader.OomKillTotal(), reader.IoPressure(),
            Disks(now, freshDisks));
    }

    private IReadOnlyList<DiskMount> Disks(DateTimeOffset now, bool fresh)
    {
        lock (_lock)
        {
            if (fresh || _disks is null || now - _disksAt >= _period || now < _disksAt)
            {
                _disks = reader.Disks();
                _disksAt = now;
            }
            return _disks;
        }
    }
}
