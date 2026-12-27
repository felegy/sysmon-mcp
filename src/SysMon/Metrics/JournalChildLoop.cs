using System.ComponentModel;

namespace SysMon.Metrics;

/// <summary>
/// The process side of a journal follower, shared by the earlyoom and the kernel follower: ONE long-lived
/// <c>journalctl -f</c> child at a time, restarted with a backoff (2 s doubling to 60 s; back to 2 s once a child ran
/// for 30 s) whenever it exits or cannot be started; a child whose stderr shows missing journal access is killed at once.
/// The loop never throws out and kills the child explicitly on cancel. What the lines mean is the owner's business:
/// it gets <c>onChildStarted</c> and <c>onLine</c> under <see cref="Gate"/> (so its own buffer and the flags below change
/// together) and may return an action that runs after the lock is released.
/// <c>onRestart</c> (for the log) gets the reason and the wait before the next start, but not at every retry: only when the
/// cause differs from the last reported one, or after a child that ran for 30 s. Without journalctl the retries never end.
/// <c>onDropped</c> gets what the action after a line threw; it must not throw.
/// </summary>
internal sealed class JournalChildLoop(
    Func<IJournalProcess?> start, TimeProvider time, Func<TimeSpan, CancellationToken, Task>? delay,
    Action<string, TimeSpan>? onRestart, Action onChildStarted, Func<string, Action?> onLine,
    Action<Exception>? onDropped = null) : IDisposable
{
    public static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan HealthyRun = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(1);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((d, ct) => Task.Delay(d, time, ct));
    private readonly CancellationTokenSource _cts = new();
    private bool _running;
    private bool _gotLine;
    private bool _noAccess;
    private DateTimeOffset _startedAt;
    private Task? _loop;

    /// <summary>Guards the flags below and whatever the owner keeps next to them (reentrant).</summary>
    public Lock Gate { get; } = new();

    /// <summary>A child is running and has not shown missing journal access. Call under <see cref="Gate"/>.</summary>
    public bool Alive => _running && !_noAccess;

    /// <summary>
    /// <see cref="Alive"/> and trusted: it printed a line, or survived <see cref="StartupGrace"/> without exiting (a journal
    /// with no matching entries prints nothing). A child that dies at once never counts. Call under <see cref="Gate"/>.
    /// </summary>
    public bool Following => Alive && (_gotLine || time.GetUtcNow() - _startedAt >= StartupGrace);

    public void Start()
    {
        lock (Gate)
        {
            if (_loop is not null || _cts.IsCancellationRequested) return;
            _loop = Task.Run(() => LoopAsync(_cts.Token));
        }
    }

    public async Task StopAsync(TimeSpan wait)
    {
        Task? loop;
        lock (Gate) loop = _loop;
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

        lock (Gate) _running = false;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var backoff = InitialBackoff;
        string? reported = null;
        while (!ct.IsCancellationRequested)
        {
            var began = time.GetUtcNow();
            string reason;
            string? cause = null; // what tells one reason from another when its text may change
            try
            {
                using var proc = start();
                if (proc is null)
                {
                    reason = "journalctl could not be started";
                }
                else
                {
                    lock (Gate)
                    {
                        onChildStarted(); // a new child replays its backlog itself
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
                        lock (Gate) _noAccess = true;
                        proc.Kill();
                    }

                    proc.NoAccessDetected += Denied;
                    if (proc.NoAccess) Denied(); // detected before the subscription
                    try
                    {
                        while (await proc.ReadLineAsync(ct).ConfigureAwait(false) is { } line) Handle(line);
                    }
                    finally
                    {
                        lock (Gate) _running = false;
                        // Cancel runs its callbacks in reverse registration order: the read's callback (registered
                        // later) can end this scope and dispose the registration above before Cancel reaches it, so
                        // the Register is only the fast path. Kill is idempotent; do not rely on Dispose for it.
                        if (ct.IsCancellationRequested) proc.Kill();
                    }

                    bool denied;
                    lock (Gate) denied = _noAccess;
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
                cause = $"{e.GetType()} {e.HResult} {(e as Win32Exception)?.NativeErrorCode}"; // the message may hold a pid or a path
            }

            if (ct.IsCancellationRequested) break;
            if (time.GetUtcNow() - began >= HealthyRun)
            {
                backoff = InitialBackoff;
                reported = null; // it worked in between: the same reason is news again
            }

            cause ??= reason;
            if (cause != reported)
            {
                reported = cause;
                try
                {
                    onRestart?.Invoke(reason, backoff);
                }
                catch (Exception)
                {
                    // A failing log sink must not stop the follower.
                }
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

    private void Handle(string line)
    {
        // "-- No entries --" is journalctl's marker, not a log line.
        if (line.Length == 0 || line.StartsWith("-- No entries", StringComparison.Ordinal)) return;
        Action? after;
        lock (Gate)
        {
            _gotLine = true;
            after = onLine(line);
        }

        if (after is null) return;
        try
        {
            after();
        }
        catch (Exception e)
        {
            // identifying the victim is best effort and must not stop the follower
            onDropped?.Invoke(e);
        }
    }
}
