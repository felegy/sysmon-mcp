using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// Keeps the raw /proc/diskstats observations of the last ~70 s (like <see cref="ContainerRateTracker"/> keeps container
/// counters) and, per observation, the load averaged over the last ~10 s: delta(counter) / delta(wall) between the
/// current observation and the newest one at least <see cref="ShortWindow"/> old. A burst of 0.2 s therefore averages to
/// a small figure, like PSI avg10 itself. With less history the oldest observation at least <see cref="MinAverage"/> old
/// is used (a shorter window), and with less than that the newest short window (low confidence: it is only the very
/// first seconds after start). Each rolling average is also kept for 60 s; the maximum of those is the 60 s figure that
/// the avg60 hold needs. Thread-safe: the monitor thread observes, tool calls peek.
/// </summary>
public sealed class DiskBusyTracker
{
    public static readonly TimeSpan ShortWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan LongWindow = TimeSpan.FromSeconds(60);

    /// <summary>Shortest averaging window used while the history is still shorter than <see cref="ShortWindow"/>.</summary>
    public static readonly TimeSpan MinAverage = TimeSpan.FromSeconds(3);

    /// <summary>Observations closer together than this reuse the last result (a window that short is mostly noise).</summary>
    public static readonly TimeSpan MinWindow = TimeSpan.FromMilliseconds(250);

    private readonly Lock _lock = new();
    private readonly List<DiskIoSnapshot> _snapshots = [];
    private readonly List<(DateTimeOffset At, double Busy, double? Queue)> _history = [];
    private DateTimeOffset? _latestAt;
    private double? _latest;
    private double? _latestQueue;
    private double _latestWindow;

    public bool HasPrevious
    {
        get { lock (_lock) return _snapshots.Count > 0; }
    }

    /// <summary>
    /// Records <paramref name="current"/> (null: unreadable, which forgets everything) and returns the averaged figures,
    /// or null while there is no window or no usable delta.
    /// </summary>
    public DiskBusy? Observe(DiskIoSnapshot? current)
    {
        lock (_lock)
        {
            if (current is null)
            {
                _snapshots.Clear();
                _history.Clear();
                _latest = _latestQueue = null;
                return null;
            }

            var prev = _snapshots.Count > 0 ? _snapshots[^1] : null;
            if (prev is not null && current.At >= prev.At && current.At - prev.At < MinWindow)
                return Summary(current.At);

            // A clock step backwards: the stored past is not comparable any more.
            if (prev is not null && current.At < prev.At) _snapshots.Clear();

            var (busy, queue, window) = Average(current);
            if (_snapshots.Count > 0 && DiskIoSnapshot.Busiest(_snapshots[^1], current) is null)
            {
                // Every counter went backwards (reset, device replaced): the older observations are not comparable.
                _snapshots.Clear();
                _history.Clear();
                busy = null;
            }

            _snapshots.Add(current);
            _snapshots.RemoveAll(s => current.At - s.At > LongWindow + ShortWindow);
            _latestAt = current.At;
            _latest = busy;
            _latestQueue = busy is null ? null : queue;
            _latestWindow = window;
            if (busy is { } b) _history.Add((current.At, b, queue));
            _history.RemoveAll(h => current.At - h.At > LongWindow || h.At > current.At);
            return Summary(current.At);
        }
    }

    private (double? Busy, double? Queue, double WindowSeconds) Average(DiskIoSnapshot current)
    {
        DiskIoSnapshot? basis = null;
        foreach (var s in _snapshots) // oldest first: the newest one at least 10 s old wins
            if (current.At - s.At >= ShortWindow) basis = s;
        if (basis is null)
            foreach (var s in _snapshots) // else the oldest one that is at least 3 s old
                if (current.At - s.At >= MinAverage) { basis = s; break; }
        basis ??= _snapshots.Count > 0 ? _snapshots[^1] : null; // low confidence: the newest short window
        if (basis is null) return (null, null, 0);
        return (DiskIoSnapshot.Busiest(basis, current), DiskIoSnapshot.Deepest(basis, current), (current.At - basis.At).TotalSeconds);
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

    /// <summary>
    /// The averages from the stored observations to <paramref name="current"/>, without recording it: a tool call's figures
    /// when the monitor's newest observation is no longer fresh (a long interval, a delayed tick). Null when nothing
    /// comparable is stored (no observation yet, a clock step backwards, a counter reset).
    /// </summary>
    public DiskBusy? Peek(DiskIoSnapshot current)
    {
        lock (_lock)
        {
            if (_snapshots.Count == 0 || current.At - _snapshots[^1].At < MinWindow) return null;
            var (busy, queue, window) = Average(current);
            return busy is { } b ? Combine(current.At, b, queue, window) : null;
        }
    }

    /// <summary>
    /// A directly measured window (the standalone sample) as the newest average, combined with the 60 s maximum of the
    /// stored averages.
    /// </summary>
    public DiskBusy Combine(DateTimeOffset now, double measured, double? measuredQueue, double windowSeconds)
    {
        lock (_lock)
        {
            var old = Summary(now);
            return new DiskBusy(measured, measured, Math.Max(measured, old?.Max60 ?? 0),
                measuredQueue, measuredQueue, Merge(measuredQueue, old?.QueueMax60), windowSeconds);
        }
    }

    private static double? Merge(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private DiskBusy? Summary(DateTimeOffset now)
    {
        if (_latest is not { } latest) return null;
        var m60 = latest;
        var q60 = _latestQueue;
        foreach (var (at, busy, queue) in _history)
        {
            var age = now - at;
            if (age < TimeSpan.Zero || age > LongWindow) continue;
            if (busy > m60) m60 = busy;
            q60 = Merge(q60, queue);
        }
        return new DiskBusy(latest, latest, m60, _latestQueue, _latestQueue, q60, _latestWindow);
    }
}
