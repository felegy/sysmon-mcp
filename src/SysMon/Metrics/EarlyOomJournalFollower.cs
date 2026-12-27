namespace SysMon.Metrics;

/// <summary>
/// Keeps the last 50 earlyoom journal lines current from ONE long-lived <c>journalctl -f</c> child, so the
/// <c>earlyoom</c> tool does not walk the whole system journal on every call. The child is restarted with a backoff
/// (2 s doubling to 60 s; back to 2 s once a child ran for 30 s) whenever it exits or cannot be started. Never throws out.
/// </summary>
public sealed class EarlyOomJournalFollower : IDisposable
{
    public const int Capacity = 50;
    public static readonly TimeSpan InitialBackoff = JournalChildLoop.InitialBackoff;
    public static readonly TimeSpan MaxBackoff = JournalChildLoop.MaxBackoff;

    /// <summary>A child that ran at least this long counts as healthy: the next restart starts from the initial backoff.</summary>
    public static readonly TimeSpan HealthyRun = JournalChildLoop.HealthyRun;

    /// <summary>
    /// A child counts as following once it printed a line, or once it has survived this long without exiting (an
    /// earlyoom journal with no entries prints nothing). A child that dies at once (no journal access) never counts.
    /// </summary>
    public static readonly TimeSpan StartupGrace = JournalChildLoop.StartupGrace;

    /// <summary>A kill line whose timestamp is younger than this counts as new (not replayed backlog).</summary>
    public static readonly TimeSpan FreshKill = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time;
    private readonly Action<EarlyOomKill>? _onKill;
    private readonly Queue<string> _lines = new(Capacity + 1);
    private readonly JournalChildLoop _loop;
    private EarlyOomLineFilter _filter = new();
    private KillMerger _kills = new();
    private string? _lastKillAt;

    /// <param name="start">Starts one child; may return null or throw when it cannot.</param>
    /// <param name="delay">The restart wait; defaults to <c>Task.Delay</c> on <paramref name="time"/>.</param>
    /// <param name="onRestart">Called with the reason and the wait before the next start (for the warn log), once per reason and not at every retry; see <see cref="JournalChildLoop"/>.</param>
    /// <param name="onKill">
    /// Called synchronously on the read loop for each kill line that is new (its timestamp is at most
    /// <see cref="FreshKill"/> old, so the replayed backlog of a new child is not included); must be quick and not throw
    /// (a throw goes to <paramref name="dropped"/> only). A further line of the same kill (see <see cref="KillMerger"/>)
    /// calls it again with the time of the first line and the signal so far.
    /// </param>
    public EarlyOomJournalFollower(
        Func<IJournalProcess?> start, TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string, TimeSpan>? onRestart = null,
        Action<EarlyOomKill>? onKill = null, DroppedErrors? dropped = null)
    {
        _onKill = onKill;
        _time = time ?? TimeProvider.System;
        _loop = new JournalChildLoop(start, _time, delay, onRestart, OnChildStarted, Add,
            e => dropped?.Report("earlyoom_kill", e));
    }

    /// <summary>Starts the read loop once; later calls do nothing.</summary>
    public void Start() => _loop.Start();

    /// <summary>
    /// The buffered lines joined with '\n' (possibly none) when a child is following; false when there is none
    /// (not started, restarting, or not yet past <see cref="StartupGrace"/>), so the caller falls back to a one-shot read.
    /// </summary>
    public bool TryGetLines(out string text)
    {
        lock (_loop.Gate)
        {
            if (_loop.Following)
            {
                text = string.Join('\n', _lines);
                return true;
            }
        }

        text = "";
        return false;
    }

    /// <summary>
    /// The journal timestamp (as written) of the newest earlyoom kill in the buffer; null when no child is following or
    /// the buffer has no kill. A further line of a known kill does not change it.
    /// </summary>
    public string? LastKillAt
    {
        get
        {
            lock (_loop.Gate) return _loop.Alive ? _lastKillAt : null;
        }
    }

    /// <summary>Stops the loop and kills the child; waits at most <paramref name="wait"/> for the loop to end.</summary>
    public Task StopAsync(TimeSpan wait) => _loop.StopAsync(wait);

    public void Dispose() => _loop.Dispose();

    private void OnChildStarted()
    {
        _lines.Clear(); // a new child replays the last 50 lines itself
        _filter = new EarlyOomLineFilter();
        _kills = new KillMerger();
        _lastKillAt = null;
    }

    private Action? Add(string raw)
    {
        // Filtered before it is kept: the kill line that explains a fragment may leave the buffer first.
        if (_filter.Next(raw) is not { } line) return null;
        var kill = line.Contains("sending ", StringComparison.Ordinal) ? ParseKill(line) : null;
        _lines.Enqueue(line);
        while (_lines.Count > Capacity) _lines.Dequeue();
        if (kill is null) return null;

        var (whole, isNew) = _kills.Add(kill);
        _kills.KeepNewest(Capacity);
        if (isNew && kill.At is { } at) _lastKillAt = at;
        return _onKill is not null && IsFresh(kill) ? () => _onKill(whole) : null; // fresh by its latest line
    }

    private static EarlyOomKill? ParseKill(string line)
    {
        var kills = EarlyOomLogParser.Parse(line);
        return kills.Count > 0 ? kills[0] : null;
    }

    private bool IsFresh(EarlyOomKill kill) =>
        JournalTime.TryParse(kill.At, out var at) && _time.GetUtcNow() - at <= FreshKill;
}
