using System.Text.Json;
using System.Threading.Channels;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Metrics;

public class EarlyOomJournalFollowerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 7, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private sealed class FakeProcess : IJournalProcess
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }

        public bool NoAccess { get; private set; }
        public event Action? NoAccessDetected;

        public void RaiseNoAccess()
        {
            NoAccess = true;
            NoAccessDetected?.Invoke();
        }

        public void Emit(string line) => _lines.Writer.TryWrite(line);

        public void Exit() => _lines.Writer.TryComplete();

        private int _reads;

        /// <summary>How many times the loop asked for a line: n means it finished handling the first n-1 lines (no sleeps needed).</summary>
        public int Reads => Volatile.Read(ref _reads);

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            return await _lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false) && _lines.Reader.TryRead(out var l) ? l : null;
        }

        public void Kill()
        {
            Killed = true;
            Exit();
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>Hands out the queued processes (null entries mean "cannot start") and records the restart waits.</summary>
    private sealed class Rig
    {
        private readonly Queue<FakeProcess?> _procs = new();
        private readonly Lock _lock = new();
        private TaskCompletionSource<bool> _delayRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool> _delayRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<TimeSpan> Delays { get; } = [];
        public int Starts { get; private set; }
        public ManualTimeProvider Time { get; } = new(T0);
        public EarlyOomJournalFollower Follower { get; }

        public Rig(Action<EarlyOomKill>? onKill = null)
        {
            Follower = new EarlyOomJournalFollower(Start, Time, Delay, onKill: onKill);
        }

        public FakeProcess Enqueue()
        {
            var p = new FakeProcess();
            lock (_lock) _procs.Enqueue(p);
            return p;
        }

        public void EnqueueFailure()
        {
            lock (_lock) _procs.Enqueue(null);
        }

        private FakeProcess? Start()
        {
            lock (_lock)
            {
                Starts++;
                return _procs.Count > 0 ? _procs.Dequeue() : null;
            }
        }

        private Task<bool> Delay(TimeSpan d, CancellationToken ct)
        {
            TaskCompletionSource<bool> release;
            lock (_lock)
            {
                Delays.Add(d);
                release = _delayRelease;
                _delayRequested.TrySetResult(true);
            }

            return release.Task.WaitAsync(ct);
        }

        /// <summary>Waits until the loop is waiting to restart, then lets it go on.</summary>
        public async Task ReleaseNextRestartAsync()
        {
            Task requested;
            lock (_lock) requested = _delayRequested.Task;
            await requested.WaitAsync(Wait);
            lock (_lock)
            {
                _delayRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var old = _delayRelease;
                _delayRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                old.TrySetResult(true);
            }
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "condition not reached in time");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private const string FreshKillLine =
        "2026-07-28T11:59:50+0000 vm earlyoom[512]: sending SIGTERM to process 4978 uid 0 \"bash\": badness 905, VmRSS 1661 MiB";

    private const string OldKillLine =
        "2026-07-28T10:00:00+0000 vm earlyoom[512]: sending SIGTERM to process 11 uid 0 \"bash\": badness 905, VmRSS 1661 MiB";

    [Fact]
    public async Task OnKill_is_called_for_a_new_kill_line_but_not_for_the_replayed_backlog()
    {
        var seen = new List<EarlyOomKill>();
        var rig = new Rig(k => { lock (seen) seen.Add(k); });
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit(OldKillLine);
        proc.Emit("2026-07-28T11:59:49+0000 vm earlyoom[512]: low memory!");
        proc.Emit(FreshKillLine);
        await UntilAsync(() => rig.Follower.TryGetLines(out var t) && t.EndsWith("1661 MiB", StringComparison.Ordinal) && t.Contains("4978", StringComparison.Ordinal));
        await UntilAsync(() => { lock (seen) return seen.Count > 0; });

        EarlyOomKill kill;
        lock (seen) kill = Assert.Single(seen);
        Assert.Equal(4978, kill.Pid);
        Assert.Equal(0, kill.Uid);
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task A_second_signal_to_the_same_process_reports_the_same_kill_again_and_keeps_LastKillAt()
    {
        var seen = new List<EarlyOomKill>();
        var rig = new Rig(k => { lock (seen) seen.Add(k); });
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit(FreshKillLine);
        proc.Emit(FreshKillLine.Replace("11:59:50", "11:59:56", StringComparison.Ordinal).Replace("SIGTERM", "SIGKILL", StringComparison.Ordinal));
        proc.Emit("after");
        await UntilAsync(() => rig.Follower.TryGetLines(out var t) && t.EndsWith("after", StringComparison.Ordinal));

        lock (seen)
            Assert.Equal([("2026-07-28T11:59:50+0000", "SIGTERM"), ("2026-07-28T11:59:50+0000", "SIGKILL")], seen.Select(k => (k.At!, k.Signal)));
        Assert.Equal("2026-07-28T11:59:50+0000", rig.Follower.LastKillAt);
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task A_throwing_OnKill_does_not_stop_the_follower()
    {
        var rig = new Rig(_ => throw new InvalidOperationException());
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit(FreshKillLine);
        proc.Emit("after");
        await UntilAsync(() => rig.Follower.TryGetLines(out var t) && t.EndsWith("after", StringComparison.Ordinal));
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task LastKillAt_is_the_newest_kill_timestamp_and_null_without_a_following_child()
    {
        var rig = new Rig();
        Assert.Null(rig.Follower.LastKillAt);
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit("2026-07-28T11:59:00+0000 vm earlyoom[512]: low memory!");
        await UntilAsync(() => rig.Follower.TryGetLines(out _) || true);
        proc.Emit(OldKillLine);
        proc.Emit(FreshKillLine);
        proc.Emit("2026-07-28T11:59:55+0000 vm earlyoom[512]: process 4978 exited");
        await UntilAsync(() => rig.Follower.TryGetLines(out var t) && t.EndsWith("exited", StringComparison.Ordinal));

        Assert.Equal("2026-07-28T11:59:50+0000", rig.Follower.LastKillAt);
        proc.Exit();
        await UntilAsync(() => rig.Follower.LastKillAt is null);
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task LastKillAt_is_null_when_the_buffer_has_no_kill()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit("2026-07-28T11:59:00+0000 vm earlyoom[512]: low memory!");
        await UntilAsync(() => rig.Follower.TryGetLines(out var t) && t.Contains("low memory", StringComparison.Ordinal));
        Assert.Null(rig.Follower.LastKillAt);
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task Ring_buffer_keeps_the_last_50_lines_in_order()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        rig.Follower.Start();
        for (var i = 1; i <= 60; i++) proc.Emit("line " + i);
        await UntilAsync(() => rig.Follower.TryGetLines(out var t) && t.EndsWith("line 60", StringComparison.Ordinal));

        Assert.True(rig.Follower.TryGetLines(out var text));
        Assert.Equal(Enumerable.Range(11, 50).Select(i => "line " + i), text.Split('\n'));
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task Journal_uses_follower_lines_and_never_runs_the_one_shot_while_alive()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        var runner = new CountingRunner();
        var reader = new EarlyOomReader(runner, time: rig.Time, follower: rig.Follower);
        rig.Follower.Start();
        proc.Emit("a");
        proc.Emit("b");
        await UntilAsync(() => rig.Follower.TryGetLines(out var t) && t == "a\nb");

        for (var i = 0; i < 3; i++)
        {
            var r = reader.ReadJournal();
            Assert.Equal(new JournalRead("a\nb", "following"), r);
        }

        Assert.Equal("a\nb", reader.Journal());
        Assert.Equal(0, runner.Calls);
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task Following_with_zero_lines_counts_as_following_after_the_startup_grace()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        var runner = new CountingRunner();
        var reader = new EarlyOomReader(runner, time: rig.Time, follower: rig.Follower);
        rig.Follower.Start();
        await UntilAsync(() => proc.Reads >= 1); // the loop marked the child running before its first read

        // Within the grace period a silent child is not trusted yet: one-shot read.
        Assert.Equal("read", reader.ReadJournal().Source);
        Assert.Equal(1, runner.Calls);

        rig.Time.Advance(EarlyOomJournalFollower.StartupGrace);
        Assert.Equal(new JournalRead("", "following"), reader.ReadJournal());
        Assert.Equal(1, runner.Calls);
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task A_child_that_exits_at_once_never_counts_as_following()
    {
        var rig = new Rig();
        rig.Enqueue().Exit();
        var runner = new CountingRunner();
        var reader = new EarlyOomReader(runner, time: rig.Time, follower: rig.Follower);
        rig.Follower.Start();
        await UntilAsync(() => rig.Delays.Count == 1);

        rig.Time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(rig.Follower.TryGetLines(out _));
        Assert.Equal("read", reader.ReadJournal().Source);
        Assert.Equal(1, runner.Calls);
        rig.Follower.Dispose();
    }

    [Fact]
    public void Journal_falls_back_to_the_one_shot_read_when_the_follower_was_never_started()
    {
        var rig = new Rig();
        var runner = new CountingRunner();
        var reader = new EarlyOomReader(runner, time: rig.Time, follower: rig.Follower);
        Assert.Equal(new JournalRead("one-shot", "read"), reader.ReadJournal());
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public void Unreadable_one_shot_is_reported_as_unreadable()
    {
        var reader = new EarlyOomReader(new CountingRunner(new CommandResult(false, "error: timeout", NotRun: true)),
            time: new ManualTimeProvider(T0));
        Assert.Equal(new JournalRead("", "unreadable"), reader.ReadJournal());
    }

    [Fact]
    public async Task Restart_backs_off_2_4_then_back_to_2_after_a_healthy_run_and_caps_at_60()
    {
        var rig = new Rig();
        var first = rig.Enqueue();
        var second = rig.Enqueue();
        var third = rig.Enqueue();
        rig.Follower.Start();

        first.Emit("x");
        await UntilAsync(() => rig.Follower.TryGetLines(out _));
        first.Exit();
        await UntilAsync(() => rig.Delays.Count == 1);
        Assert.False(rig.Follower.TryGetLines(out _)); // restarting: not alive
        Assert.Equal([TimeSpan.FromSeconds(2)], rig.Delays);
        Assert.True(first.Disposed);

        await rig.ReleaseNextRestartAsync();
        await UntilAsync(() => rig.Starts == 2);
        second.Exit(); // died at once again
        await UntilAsync(() => rig.Delays.Count == 2);
        Assert.Equal(TimeSpan.FromSeconds(4), rig.Delays[1]);

        await rig.ReleaseNextRestartAsync();
        await UntilAsync(() => rig.Starts == 3);
        rig.Time.Advance(EarlyOomJournalFollower.HealthyRun); // the third child ran healthily
        third.Exit();
        await UntilAsync(() => rig.Delays.Count == 3);
        Assert.Equal(EarlyOomJournalFollower.InitialBackoff, rig.Delays[2]);

        // Start failures keep doubling up to the cap.
        for (var i = 0; i < 8; i++) rig.EnqueueFailure();
        for (var i = 0; i < 7; i++)
        {
            await rig.ReleaseNextRestartAsync();
            await UntilAsync(() => rig.Delays.Count == 4 + i);
        }

        Assert.Equal([2, 4, 2, 4, 8, 16, 32, 60, 60, 60], rig.Delays.Select(d => (int)d.TotalSeconds));
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task Failing_start_and_log_callback_never_throw_out_and_the_restart_is_logged()
    {
        var logged = new List<(string, TimeSpan)>();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var follower = new EarlyOomJournalFollower(
            () => throw new InvalidOperationException("no journalctl"), new ManualTimeProvider(T0),
            (_, ct) => Task.Delay(Timeout.Infinite, ct),
            (reason, wait) =>
            {
                logged.Add((reason, wait));
                tcs.TrySetResult();
                throw new InvalidOperationException("sink broke");
            });
        follower.Start();
        await tcs.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal(("journalctl failed: no journalctl", EarlyOomJournalFollower.InitialBackoff), logged[0]);
        Assert.False(follower.TryGetLines(out _));
        await follower.StopAsync(Wait);
    }

    [Fact]
    public async Task A_child_that_only_prints_the_no_access_hint_is_never_following_and_is_restarted()
    {
        var rig = new Rig();
        var silent = rig.Enqueue();
        var next = rig.Enqueue();
        var runner = new CountingRunner();
        var reader = new EarlyOomReader(runner, time: rig.Time, follower: rig.Follower);
        rig.Follower.Start();
        await UntilAsync(() => silent.Reads >= 1);

        silent.RaiseNoAccess();
        rig.Time.Advance(TimeSpan.FromSeconds(5)); // past the grace period: it would count as following without the hint
        await UntilAsync(() => rig.Delays.Count == 1);
        Assert.True(silent.Killed);
        Assert.False(rig.Follower.TryGetLines(out _));
        Assert.Equal("read", reader.ReadJournal().Source);

        await rig.ReleaseNextRestartAsync();
        await UntilAsync(() => rig.Starts == 2);
        next.Emit("ok");
        await UntilAsync(() => rig.Follower.TryGetLines(out var t) && t == "ok");
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task No_access_hint_seen_before_the_loop_subscribes_is_honoured()
    {
        var rig = new Rig();
        var p = rig.Enqueue();
        p.RaiseNoAccess();
        rig.Follower.Start();
        await UntilAsync(() => rig.Delays.Count == 1);
        Assert.True(p.Killed);
        rig.Follower.Dispose();
    }

    [Theory]
    [InlineData("Hint: You are currently not seeing messages from other users and the system.", true)]
    [InlineData("No journal files were opened due to INSUFFICIENT PERMISSIONS.", true)]
    [InlineData("-- No entries --", false)]
    [InlineData("", false)]
    public void Journal_access_notices_are_recognised(string text, bool denied) =>
        Assert.Equal(denied, JournalAccess.IsDenied(text));

    [Fact]
    public void One_shot_with_the_no_access_hint_is_unreadable_and_cached_briefly()
    {
        var time = new ManualTimeProvider(T0);
        var runner = new CountingRunner(new CommandResult(true, "-- No entries --",
            Stderr: "Hint: You are currently not seeing messages from other users and the system."));
        var reader = new EarlyOomReader(runner, time: time);
        Assert.Equal(new JournalRead("", "unreadable"), reader.ReadJournal());
        Assert.Equal(new JournalRead("", "unreadable"), reader.ReadJournal());
        Assert.Equal(1, runner.Calls);
        time.Advance(EarlyOomReader.JournalFailureTtl + TimeSpan.FromMilliseconds(1));
        reader.ReadJournal();
        Assert.Equal(2, runner.Calls);
    }

    [Fact]
    public async Task Stop_kills_the_child_and_ends_the_loop()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit("a");
        await UntilAsync(() => rig.Follower.TryGetLines(out _));

        await rig.Follower.StopAsync(Wait).WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.True(proc.Killed);
        Assert.True(proc.Disposed);
        Assert.False(rig.Follower.TryGetLines(out _));
        Assert.Equal(1, rig.Starts); // no restart after the stop
    }

    [Fact]
    public async Task Stop_during_the_restart_wait_ends_the_loop()
    {
        var rig = new Rig();
        rig.Enqueue().Exit();
        rig.Follower.Start();
        await UntilAsync(() => rig.Delays.Count == 1);

        await rig.Follower.StopAsync(Wait).WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(1, rig.Starts);
    }

    [Fact]
    public async Task Dispose_kills_the_child_without_a_restart()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit("a");
        await UntilAsync(() => rig.Follower.TryGetLines(out _));

        rig.Follower.Dispose();
        await UntilAsync(() => proc.Killed);
        Assert.False(rig.Follower.TryGetLines(out _));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, rig.Starts);
    }

    [Theory]
    [InlineData("following")]
    [InlineData("read")]
    [InlineData("unreadable")]
    public void Payload_carries_the_journal_field(string source)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) EarlyOomPayload.Write(w, "active", 1, "", source);
        using var doc = JsonDocument.Parse(ms.ToArray());
        Assert.Equal(source, doc.RootElement.GetProperty("journal").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("kills").GetArrayLength());
    }

    private sealed class CountingRunner(CommandResult? result = null) : CommandRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public override CommandResult Run(string file, string[] args, TimeSpan timeout)
        {
            Interlocked.Increment(ref _calls);
            return result ?? new CommandResult(true, "one-shot");
        }
    }
}
