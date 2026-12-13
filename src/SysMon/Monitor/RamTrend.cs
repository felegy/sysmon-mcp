namespace SysMon.Monitor;

/// <summary>A fall in free RAM: <paramref name="DropPp"/> percentage points over <paramref name="Seconds"/>.</summary>
public readonly record struct RamFall(double DropPp, double Seconds)
{
    public double RatePerSecond => DropPp / Seconds;
}

/// <summary>
/// The recent history of RAM available (percent) that the fast-drop rule and the peaks need: a small queue of
/// (time, percent) pairs, pruned to the window on every <see cref="Add"/>, so it does not grow or allocate per tick.
/// Times are real timestamps, so any sampling interval works. Thread-safe (the monitor writes, tool calls read).
/// </summary>
public sealed class RamTrend(TimeSpan window)
{
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(500);

    private readonly Lock _lock = new();
    private readonly Queue<(DateTimeOffset At, double Pct)> _history = new();
    private DateTimeOffset _last;

    public void Add(DateTimeOffset at, double pct)
    {
        lock (_lock)
        {
            if (_history.Count > 0 && at <= _last) _history.Clear(); // clock stepped back: start over
            _last = at;
            _history.Enqueue((at, pct));
            while (_history.Count > 1 && at - _history.Peek().At > window + Slack) _history.Dequeue();
        }
    }

    /// <summary>
    /// The change from the oldest remembered sample that is at most the window (plus half a second) old to
    /// (<paramref name="at"/>, <paramref name="pct"/>): the drop in percentage points (0 if RAM rose) and the real age of
    /// that sample in seconds. Null if that sample is younger than half the window (too little history).
    /// </summary>
    public RamFall? Span(DateTimeOffset at, double pct)
    {
        lock (_lock)
        {
            foreach (var (t, p) in _history)
            {
                var age = at - t;
                if (age > window + Slack) continue;
                if (age < window / 2) return null;
                return new RamFall(Math.Max(0, p - pct), age.TotalSeconds);
            }
        }
        return null;
    }
}
