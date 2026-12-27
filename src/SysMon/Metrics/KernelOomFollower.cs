namespace SysMon.Metrics;

/// <summary>
/// Follows the kernel messages of this boot (<c>journalctl -k -f</c>, one child, same process handling as
/// <see cref="EarlyOomJournalFollower"/>: see <see cref="JournalChildLoop"/>) and keeps the last
/// <see cref="Capacity"/> OOM kills the kernel announced. The lines are filtered in-process (no <c>--grep</c>: it may not be
/// compiled in) and the two lines of a kill are joined by <see cref="KernelOomJoiner"/>; a once-a-second timer emits a
/// kill whose partner line never came. Never throws out.
/// </summary>
public sealed class KernelOomFollower : IDisposable
{
    public const int Capacity = 50;

    private readonly TimeProvider _time;
    private readonly Action<KernelOomKill>? _onKill;
    private readonly DroppedErrors? _dropped;
    private readonly List<KernelOomKill> _kills = [];
    private readonly KernelOomJoiner _joiner = new();
    private readonly JournalChildLoop _loop;
    private ITimer? _timer;
    private string? _lastKillAt;
    private DateTimeOffset? _lastKillTime;

    /// <param name="start">Starts one child; may return null or throw when it cannot.</param>
    /// <param name="onRestart">Called with the reason and the wait before the next start (for the warn log), once per reason and not at every retry.</param>
    /// <param name="onKill">
    /// Called on the read loop for each kill that is new (its timestamp at most <see cref="EarlyOomJournalFollower.FreshKill"/>
    /// old, so the replayed backlog of a new child is not included); must be quick; a throw goes to <paramref name="dropped"/> only.
    /// </param>
    public KernelOomFollower(
        Func<IJournalProcess?> start, TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Action<string, TimeSpan>? onRestart = null, Action<KernelOomKill>? onKill = null,
        DroppedErrors? dropped = null)
    {
        _time = time ?? TimeProvider.System;
        _onKill = onKill;
        _dropped = dropped;
        // No onDropped: Run reports a failing callback itself, also for the kills that the timer emits.
        _loop = new JournalChildLoop(start, _time, delay, onRestart, OnChildStarted, OnLine);
    }

    public void Start()
    {
        _loop.Start();
        lock (_loop.Gate)
            _timer ??= _time.CreateTimer(_ => FlushPending(), null, JournalChildLoop.StartupGrace, JournalChildLoop.StartupGrace);
    }

    /// <summary>
    /// The buffered kills (oldest first, possibly none) when a child is following; false when there is none (not started,
    /// restarting, not yet past the startup grace, or no journal access), so the caller falls back to a one-shot read.
    /// </summary>
    public bool TryGetKills(out IReadOnlyList<KernelOomKill> kills)
    {
        lock (_loop.Gate)
        {
            if (_loop.Following)
            {
                kills = [.. _kills];
                return true;
            }
        }

        kills = [];
        return false;
    }

    /// <summary>The journal timestamp (as written) of the newest kill in the buffer; null without a live child or kill.</summary>
    public string? LastKillAt
    {
        get
        {
            lock (_loop.Gate) return _loop.Alive ? _lastKillAt : null;
        }
    }

    /// <summary>Emits the kills that have waited for their second line in vain. Called by the timer; internal for tests.</summary>
    internal void FlushPending()
    {
        List<Action>? after = null;
        lock (_loop.Gate)
        {
            if (!_loop.Alive) return;
            after = Accept(_joiner.Flush(_time.GetUtcNow()));
        }

        Run(after);
    }

    public Task StopAsync(TimeSpan wait)
    {
        DisposeTimer();
        return _loop.StopAsync(wait);
    }

    public void Dispose()
    {
        DisposeTimer();
        _loop.Dispose();
    }

    private void DisposeTimer()
    {
        ITimer? timer;
        lock (_loop.Gate)
        {
            timer = _timer;
            _timer = null;
        }

        timer?.Dispose();
    }

    private void OnChildStarted()
    {
        _kills.Clear(); // a new child replays the last 200 kernel lines itself
        _joiner.Flush(DateTimeOffset.MaxValue, all: true);
        _lastKillAt = null;
        _lastKillTime = null;
    }

    private Action? OnLine(string line)
    {
        // Cheap pre-filter: nearly every kernel line is something else.
        if (!line.Contains("oom-kill:", StringComparison.Ordinal) && !line.Contains("Killed process ", StringComparison.Ordinal))
            return null;
        var after = Accept(_joiner.Add(line, _time.GetUtcNow()));
        return after.Count == 0 ? null : () => Run(after);
    }

    // Under the gate: stores the kills, returns the callbacks for the fresh ones.
    private List<Action> Accept(IReadOnlyList<KernelOomKill> kills)
    {
        var after = new List<Action>();
        foreach (var kill in kills)
        {
            _kills.Add(kill);
            if (_kills.Count > Capacity) _kills.RemoveAt(0);
            var parsed = JournalTime.TryParse(kill.At, out var at);
            if (parsed && kill.At is { } text && (_lastKillTime is null || at > _lastKillTime))
            {
                _lastKillAt = text;
                _lastKillTime = at;
            }

            if (parsed && _onKill is not null && _time.GetUtcNow() - at <= EarlyOomJournalFollower.FreshKill)
            {
                var k = kill;
                after.Add(() => _onKill(k));
            }
        }

        return after;
    }

    private void Run(List<Action>? actions)
    {
        if (actions is null) return;
        foreach (var a in actions)
        {
            try
            {
                a();
            }
            catch (Exception e)
            {
                // identifying the victim is best effort and must not stop the follower
                _dropped?.Report("kernel_kill", e);
            }
        }
    }
}
