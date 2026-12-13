using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// The stall rate of the memory PSI lines over the short window, in percent of wall time: the growth of the monotonic
/// <c>total=</c> counter (microseconds) divided by the elapsed microseconds. A line is null if it cannot be judged.
/// </summary>
public readonly record struct PsiRates(double? Some, double? Full, double Seconds);

/// <summary>
/// A short history of the memory PSI <c>total</c> counters (some and full) with timestamps, like <see cref="RamTrend"/>:
/// pruned to the window on every <see cref="Add"/>, so it neither grows nor allocates per tick. The averages avg10/avg60
/// decay slowly after a stall ends; the counter shows at once whether tasks are still stalling. It is used only to clear a
/// PSI condition, never to raise one. Thread-safe (the monitor writes, tool calls read).
/// </summary>
public sealed class PsiTrend(TimeSpan window)
{
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(500);

    private readonly Lock _lock = new();
    private readonly Queue<(DateTimeOffset At, long? Some, long? Full)> _history = new();
    private DateTimeOffset _last;

    /// <summary>The window; zero means the feature is off and nothing is remembered.</summary>
    public TimeSpan Window => window;

    public void Add(DateTimeOffset at, PsiResource? psi)
    {
        if (window <= TimeSpan.Zero) return;
        lock (_lock)
        {
            var some = psi?.Some?.TotalUs;
            var full = psi?.Full?.TotalUs;
            if (_history.Count > 0 && at <= _last) _history.Clear(); // clock stepped back: start over
            _last = at;
            _history.Enqueue((at, some, full));
            while (_history.Count > 1 && at - _history.Peek().At > window + Slack) _history.Dequeue();
        }
    }

    /// <summary>
    /// The rates from the oldest remembered sample that is at most the window (plus half a second) old to
    /// <paramref name="psi"/> at <paramref name="at"/>. Null if the feature is off, there is too little history (the base
    /// sample is younger than half the window) or <paramref name="psi"/> is null. A line whose total is missing, or went
    /// backwards (counter reset or wrap), is null.
    /// </summary>
    public PsiRates? Rates(DateTimeOffset at, PsiResource? psi)
    {
        if (window <= TimeSpan.Zero || psi is null) return null;
        lock (_lock)
        {
            foreach (var (t, some, full) in _history)
            {
                var age = at - t;
                if (age > window + Slack) continue;
                if (age < window / 2) return null;
                var us = age.TotalSeconds * 1_000_000;
                return new PsiRates(Rate(some, psi.Some?.TotalUs, us), Rate(full, psi.Full?.TotalUs, us), age.TotalSeconds);
            }
        }
        return null;
    }

    private static double? Rate(long? before, long? now, double elapsedUs)
    {
        if (before is not { } b || now is not { } n || n < b || elapsedUs <= 0) return null;
        return (n - b) / elapsedUs * 100;
    }
}
