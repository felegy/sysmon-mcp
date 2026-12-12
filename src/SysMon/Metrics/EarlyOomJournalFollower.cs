namespace SysMon.Metrics;

/// <summary>
/// Keeps the last 50 earlyoom journal lines current from ONE long-lived <c>journalctl -f</c> child, so the
/// <c>earlyoom</c> tool does not walk the whole system journal on every call. The child is restarted with a backoff
/// (2 s doubling to 60 s; back to 2 s once a child ran for 30 s) whenever it exits or cannot be started. Never throws out.
/// </summary>
public sealed class EarlyOomJournalFollower : IDisposable
{
    public const int Capacity = 50;
    public static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    /// <summary>A child that ran at least this long counts as healthy: the next restart starts from the initial backoff.</summary>
    public static readonly TimeSpan HealthyRun = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A child counts as following once it printed a line, or once it has survived this long without exiting (an
    /// earlyoom journal with no entries prints nothing). A child that dies at once (no journal access) never counts.
    /// </summary>
    public static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(1);

    /// <summary>A kill line whose timestamp is younger than this counts as new (not replayed backlog).</summary>
    public static readonly TimeSpan FreshKill = TimeSpan.FromSeconds(30);

    private readonly Func<IJournalProcess?> _start;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Action<string, TimeSpan>? _onRestart;
    private readonly Action<EarlyOomKill>? _onKill;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _gate = new();
    private readonly Queue<string> _lines = new(Capacity + 1);
    private bool _running;
    private bool _gotLine;
    private bool _noAccess;
    private string? _lastKillAt;
    private DateTimeOffset _startedAt;
    private Task? _loop;

    /// <param name="start">Starts one child; may return null or throw when it cannot.</param>
    /// <param name="delay">The restart wait; defaults to <c>Task.Delay</c> on <paramref name="time"/>.</param>
    /// <param name="onRestart">Called with the reason and the wait before the next start (for the warn log).</param>
    /// <param name="onKill">
    /// Called synchronously on the read loop for each kill line that is new (its timestamp is at most
    /// <see cref="FreshKill"/> old, so the replayed backlog of a new child is not included); must be quick and not throw
    /// (a throw is swallowed).
    /// </param>
    public EarlyOomJournalFollower(
        Func<IJournalProcess?> start, TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string, TimeSpan>? onRestart = null,
        Action<EarlyOomKill>? onKill = null)
    {
        _onKill = onKill;
        _start = start;
        _time = time ?? TimeProvider.System;
        _delay = delay ?? ((d, ct) => Task.Delay(d, _time, ct));
        _onRestart = onRestart;
    }

    /// <summary>Starts the read loop once; later calls do nothing.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null || _cts.IsCancellationRequested) return;
            _loop = Task.Run(() => LoopAsync(_cts.Token));
        }
    }

    /// <summary>
    /// The buffered lines joined with '\n' (possibly none) when a child is following; false when there is none
    /// (not started, restarting, or not yet past <see cref="StartupGrace"/>), so the caller falls back to a one-shot read.
    /// </summary>
    public bool TryGetLines(out string text)
    {
        lock (_gate)
        {
            if (_running && !_noAccess && (_gotLine || _time.GetUtcNow() - _startedAt >= StartupGrace))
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
    /// the buffer has no kill.
    /// </summary>
    public string? LastKillAt
    {
        get
        {
            lock (_gate) return _running && !_noAccess ? _lastKillAt : null;
        }
    }

    /// <summary>Stops the loop and kills the child; waits at most <paramref name="wait"/> for the loop to end.</summary>
    public async Task StopAsync(TimeSpan wait)
    {
        Task? loop;
        lock (_gate) loop = _loop;
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (loop is not null) await loop.WaitAsync(wait, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or ObjectDisposedException)
        {
            // The loop only holds a killed child; give up waiting rather than hang the shutdown.
        }
    }

    public void Dispose()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        lock (_gate) _running = false;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var backoff = InitialBackoff;
        while (!ct.IsCancellationRequested)
        {
            var began = _time.GetUtcNow();
            string reason;
            try
            {
                using var proc = _start();
                if (proc is null)
                {
                    reason = "journalctl could not be started";
                }
                else
                {
                    lock (_gate)
                    {
                        _lines.Clear(); // a new child replays the last 50 lines itself
                        _lastKillAt = null;
                        _gotLine = false;
                        _noAccess = false;
                        _startedAt = began;
                        _running = true;
                    }

                    using var kill = ct.Register(proc.Kill);
                    // journalctl -f keeps running without journal access and prints nothing but a stderr hint: stop
                    // trusting it at once, kill it, and let the backoff recheck later.
                    void Denied()
                    {
                        lock (_gate) _noAccess = true;
                        proc.Kill();
                    }

                    proc.NoAccessDetected += Denied;
                    if (proc.NoAccess) Denied(); // detected before the subscription
                    try
                    {
                        while (await proc.ReadLineAsync(ct).ConfigureAwait(false) is { } line) Add(line);
                    }
                    finally
                    {
                        lock (_gate) _running = false;
                        // Cancel runs its callbacks in reverse registration order: the read's callback (registered
                        // later) can end this scope and dispose the registration above before Cancel reaches it, so
                        // the Register is only the fast path. Kill is idempotent; do not rely on Dispose for it.
                        if (ct.IsCancellationRequested) proc.Kill();
                    }

                    bool denied;
                    lock (_gate) denied = _noAccess;
                    reason = denied ? "no access to the system journal" : "journalctl exited";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                reason = "journalctl failed: " + e.Message;
            }

            if (ct.IsCancellationRequested) break;
            if (_time.GetUtcNow() - began >= HealthyRun) backoff = InitialBackoff;
            try
            {
                _onRestart?.Invoke(reason, backoff);
            }
            catch (Exception)
            {
                // A failing log sink must not stop the follower.
            }

            try
            {
                await _delay(backoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // A broken delay must not turn the restart into a busy loop; the next lap waits again.
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private void Add(string line)
    {
        // "-- No entries --" is journalctl's marker, not a log line.
        if (line.Length == 0 || line.StartsWith("-- No entries", StringComparison.Ordinal)) return;
        var kill = line.Contains("sending ", StringComparison.Ordinal) ? ParseKill(line) : null;
        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > Capacity) _lines.Dequeue();
            _gotLine = true;
            if (kill?.At is { } at) _lastKillAt = at;
        }

        if (kill is not null && _onKill is not null && IsFresh(kill))
        {
            try
            {
                _onKill(kill);
            }
            catch (Exception)
            {
                // identifying the victim is best effort and must not stop the follower
            }
        }
    }

    private static EarlyOomKill? ParseKill(string line)
    {
        var kills = EarlyOomLogParser.Parse(line);
        return kills.Count > 0 ? kills[0] : null;
    }

    private bool IsFresh(EarlyOomKill kill) =>
        Hooks.HookDecider.TryParseAt(kill.At, out var at) && _time.GetUtcNow() - at <= FreshKill;
}
