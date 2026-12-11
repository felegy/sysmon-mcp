using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// Keeps the previous /proc/diskstats observation (like <see cref="ContainerRateTracker"/> keeps container counters) and
/// the busy percentage of each window for the last minute. Thread-safe: the monitor thread observes, tool calls peek.
/// </summary>
public sealed class DiskBusyTracker
{
    public static readonly TimeSpan ShortWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan LongWindow = TimeSpan.FromSeconds(60);

    /// <summary>Observations closer together than this reuse the last result (a window that short is mostly noise).</summary>
    public static readonly TimeSpan MinWindow = TimeSpan.FromMilliseconds(250);

    private readonly Lock _lock = new();
    private readonly List<(DateTimeOffset At, double Busy)> _history = [];
    private DiskIoSnapshot? _previous;
    private DateTimeOffset? _latestAt;
    private double? _latest;

    public bool HasPrevious
    {
        get { lock (_lock) return _previous is not null; }
    }

    /// <summary>
    /// Records <paramref name="current"/> (null: unreadable, which forgets the previous observation) and returns the busy
    /// figures, or null while there is no window or no usable delta.
    /// </summary>
    public DiskBusy? Observe(DiskIoSnapshot? current)
    {
        lock (_lock)
        {
            if (current is null)
            {
                _previous = null;
                _history.Clear();
                _latest = null;
                return null;
            }

            if (_previous is { } prev && current.At >= prev.At && current.At - prev.At < MinWindow)
                return Summary(current.At);

            var busy = _previous is { } p ? DiskIoSnapshot.Busiest(p, current) : null;
            _previous = current;
            _latestAt = current.At;
            _latest = busy;
            if (busy is { } b) _history.Add((current.At, b));
            _history.RemoveAll(h => current.At - h.At > LongWindow || h.At > current.At);
            return Summary(current.At);
        }
    }

    /// <summary>The newest figures if observed within <paramref name="maxAge"/> of <paramref name="now"/>, else null.</summary>
    public DiskBusy? Latest(DateTimeOffset now, TimeSpan maxAge)
    {
        lock (_lock)
        {
            if (_latestAt is not { } at || now < at || now - at > maxAge) return null;
            return Summary(now);
        }
    }

    /// <summary>The maxima of the stored windows combined with an extra, directly measured one.</summary>
    public DiskBusy Combine(DateTimeOffset now, double measured)
    {
        lock (_lock)
        {
            var old = Summary(now);
            return new DiskBusy(measured, Math.Max(measured, old?.Max10 ?? 0), Math.Max(measured, old?.Max60 ?? 0));
        }
    }

    private DiskBusy? Summary(DateTimeOffset now)
    {
        if (_latest is not { } latest) return null;
        double m10 = latest, m60 = latest;
        foreach (var (at, busy) in _history)
        {
            var age = now - at;
            if (age < TimeSpan.Zero || age > LongWindow) continue;
            if (busy > m60) m60 = busy;
            if (age <= ShortWindow && busy > m10) m10 = busy;
        }
        return new DiskBusy(latest, m10, m60);
    }
}
