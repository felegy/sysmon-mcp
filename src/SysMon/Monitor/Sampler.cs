using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// Reads one <see cref="Sample"/>. Memory and PSI are read on every call. The disk list (mountinfo plus statvfs) is
/// costly next to a 1 s tick, so it is cached and refreshed at most every <c>diskRefresh</c> (default 10 s), unless a
/// caller asks for fresh data. Block device utilisation and queue depth come from /proc/diskstats: <see cref="Take()"/> (the monitor's
/// tick) records an observation and measures against the previous one; <see cref="Take(bool)"/> (tool calls, --check)
/// reuses a monitor observation younger than 3 s (its figures are averages over the last ~10 s), otherwise reads twice
/// 2 s apart (weaker burst filtering than the running monitor). Thread-safe: the monitor thread
/// and tool calls share one instance.
/// </summary>
public sealed class Sampler(MetricsReader reader, TimeProvider time, TimeSpan? diskRefresh = null, Action<TimeSpan>? sleep = null,
    IReadOnlyList<WatchedCgroup>? watched = null)
{
    public static readonly TimeSpan DefaultDiskRefresh = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan BusyFreshFor = TimeSpan.FromSeconds(3);
    /// <summary>The standalone sample window (no fresh monitor observation): long enough to dilute a short burst.</summary>
    public static readonly TimeSpan BusyWindow = TimeSpan.FromSeconds(2);

    /// <summary>The monitor's very first window, so that the first tick does not wait long.</summary>
    public static readonly TimeSpan FirstWindow = TimeSpan.FromMilliseconds(500);

    private readonly TimeSpan _period = diskRefresh ?? DefaultDiskRefresh;
    private readonly Action<TimeSpan> _sleep = sleep ?? Thread.Sleep;
    private readonly Lock _lock = new();
    private readonly Lock _busyLock = new();
    private readonly DiskBusyTracker _busy = new();
    private readonly IReadOnlyList<WatchedCgroup> _watched = watched ?? [];
    private readonly Lock _watchedLock = new();
    private readonly Dictionary<string, long> _lastOomKill = [];
    private readonly Dictionary<string, (DateTimeOffset At, long Total)> _lastFull = [];
    private IReadOnlyList<DiskMount>? _disks;
    private DateTimeOffset _disksAt;

    /// <summary>The monitor's sample: records a diskstats observation.</summary>
    public Sample Take()
    {
        var now = time.GetUtcNow();
        DiskBusy? busy;
        lock (_busyLock)
        {
            var hadPrevious = _busy.HasPrevious;
            var snapshot = reader.DiskIo(now);
            busy = _busy.Observe(snapshot);
            if (busy is null && !hadPrevious && snapshot is not null)
            {
                // The very first observation has no window; take one now so the first tick does not fall back to PSI
                // alone on a machine whose pressure is not disk related.
                _sleep(FirstWindow);
                now = time.GetUtcNow();
                busy = _busy.Observe(reader.DiskIo(now));
            }
        }
        return Build(now, freshDisks: false, busy, record: true);
    }

    /// <summary>A tool call's sample.</summary>
    public Sample Take(bool freshDisks)
    {
        var now = time.GetUtcNow();
        DiskBusy? busy;
        lock (_busyLock)
        {
            busy = _busy.Latest(now, BusyFreshFor);
            if (busy is null)
            {
                busy = MeasureBusy(now);
                now = time.GetUtcNow();
            }
        }
        return Build(now, freshDisks, busy, record: false);
    }

    private DiskBusy? MeasureBusy(DateTimeOffset now)
    {
        var first = reader.DiskIo(now);
        if (first is null) return null;
        _sleep(BusyWindow);
        var at = time.GetUtcNow();
        var second = reader.DiskIo(at);
        if (second is null || DiskIoSnapshot.Busiest(first, second) is not { } measured) return null;
        return _busy.Combine(at, measured, DiskIoSnapshot.Deepest(first, second), (at - now).TotalSeconds);
    }

    private Sample Build(DateTimeOffset now, bool freshDisks, DiskBusy? busy, bool record) =>
        new(now, reader.Memory(), reader.MemoryPressure(), reader.OomKillTotal(), reader.IoPressure(),
            Disks(now, freshDisks), busy, reader.CpuPressure(), reader.OwnMemory(), Watched(record, now));

    private IReadOnlyList<DiskMount> Disks(DateTimeOffset now, bool fresh)
    {
        lock (_lock)
        {
            if (fresh || _disks is null || now - _disksAt >= _period || now < _disksAt)
            {
                // The one place where excluded mounts leave the monitor: health, peaks and the health payload all use this list.
                _disks = reader.Disks().Where(d => !d.Excluded).ToList();
                _disksAt = now;
            }
            return _disks;
        }
    }

    // The full-stall rate of a watched cgroup since the monitor's previous observation, from the memory.pressure total=
    // counter. Like the oom_kill baseline, only the monitor's sample moves it. An interval under half a second (a tool call
    // right after a tick) or a counter that went backwards is not judged: null, and the assessor then trusts avg10.
    private double? StallRate(string path, WatchedUsage u, DateTimeOffset now, bool record)
    {
        if (u.Psi?.Full?.TotalUs is not { } total)
        {
            if (record) _lastFull.Remove(path);
            return null;
        }
        double? rate = null;
        if (_lastFull.TryGetValue(path, out var before))
        {
            var us = (now - before.At).TotalSeconds * 1_000_000;
            if (us >= 500_000 && total >= before.Total) rate = (total - before.Total) / us * 100;
        }
        if (record) _lastFull[path] = (now, total);
        return rate;
    }

    // Every call reads the files. The oom_kill growth is measured against the monitor's previous observation; only the
    // monitor's own sample (record) moves that baseline, so a tool call between two ticks sees the same growth the next tick will.
    private List<WatchedUsage> Watched(bool record, DateTimeOffset now)
    {
        if (_watched.Count == 0) return [];
        var result = new List<WatchedUsage>(_watched.Count);
        lock (_watchedLock)
        {
            foreach (var c in _watched)
            {
                var u = reader.Watched(c);
                if (u.Events?.OomKill is { } kills)
                {
                    var increase = _lastOomKill.TryGetValue(c.Path, out var before) && kills > before ? kills - before : 0;
                    if (record) _lastOomKill[c.Path] = kills;
                    u = u with { OomKillIncrease = increase };
                }
                else if (record)
                {
                    _lastOomKill.Remove(c.Path);
                }
                u = u with { StallRatePct = StallRate(c.Path, u, now, record) };
                result.Add(u);
            }
        }
        return result;
    }
}
