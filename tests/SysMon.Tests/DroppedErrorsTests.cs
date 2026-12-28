using SysMon.Events;
using SysMon.Hosting;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Tests.Metrics;
using SysMon.Tests.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests;

public sealed class DroppedErrorsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly ManualTimeProvider _time = new(T0);
    private readonly List<string> _log = [];
    private readonly DroppedErrors _dropped;

    // Without a root every read throws, unlike a missing directory.
    private readonly MetricsReader _brokenReader = new(new ProcFs(null!));

    public DroppedErrorsTests() =>
        _dropped = new DroppedErrors(_time, (place, error) => { lock (_log) _log.Add($"{place} {error}"); });

    private string[] Logged()
    {
        lock (_log) return [.. _log];
    }

    // ---- the helper ----

    [Fact]
    public void The_first_failure_of_a_place_is_logged_then_at_most_one_per_hour()
    {
        _dropped.Report("a", new InvalidOperationException("secret"));
        Assert.Equal(["a InvalidOperationException"], Logged()); // the type only, never the message

        _dropped.Report("a", new InvalidOperationException());
        _time.Advance(DroppedErrors.Every - TimeSpan.FromSeconds(1));
        _dropped.Report("a", new IOException()); // another type does not count as another place
        Assert.Single(Logged());

        _time.Advance(TimeSpan.FromSeconds(1));
        _dropped.Report("a", new IOException());
        _dropped.Report("a", new IOException());
        Assert.Equal(["a InvalidOperationException", "a IOException"], Logged());
    }

    [Fact]
    public void Each_place_has_its_own_hour()
    {
        _dropped.Report("a", new IOException());
        _time.Advance(TimeSpan.FromMinutes(30));
        _dropped.Report("b", new IOException());
        _time.Advance(TimeSpan.FromMinutes(30));
        _dropped.Report("a", new IOException());
        _dropped.Report("b", new IOException());
        Assert.Equal(["a IOException", "b IOException", "a IOException"], Logged());
    }

    [Fact]
    public void A_clock_that_was_set_back_does_not_silence_a_place()
    {
        _dropped.Report("a", new IOException());
        _time.Advance(TimeSpan.FromDays(-1));
        _dropped.Report("a", new IOException());
        Assert.Equal(2, Logged().Length);
    }

    [Fact]
    public void A_throwing_sink_does_not_escape()
    {
        var calls = 0;
        var dropped = new DroppedErrors(_time, (_, _) => { calls++; throw new IOException("stderr is gone"); });
        dropped.Report("a", new InvalidOperationException());
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Many_threads_log_one_failure()
    {
        Parallel.For(0, 1000, _ => _dropped.Report("a", new IOException()));
        Assert.Single(Logged());
    }

    // ---- the places ----

    [Fact]
    public void Container_rates()
    {
        new ContainerWatcher(_brokenReader, TimeSpan.FromSeconds(1), new ContainerPeaks(), dropped: _dropped).Observe(T0);
        Assert.Equal(["container_rates ArgumentNullException"], Logged());
    }

    [Fact]
    public void Process_snapshot_and_kill_identity()
    {
        var identifier = new KillIdentifier(_brokenReader, _time, _dropped);
        identifier.Snapshot(T0);
        Assert.Equal(["process_snapshot ArgumentNullException"], Logged());
        identifier.Record(Kill);
        Assert.Equal(["process_snapshot ArgumentNullException", "kill_identity ArgumentNullException"], Logged());
    }

    [Fact]
    public void Kill_lookup()
    {
        var identifier = new KillIdentifier(_brokenReader, _time, _dropped);
        Assert.Equal(KillIdentity.Unknown, identifier.Resolve(Kill with { Uid = 1000 })); // the user name cannot be read
        Assert.Equal(["kill_lookup ArgumentNullException"], Logged());
    }

    [Fact]
    public void Kernel_kill_identity()
    {
        var kill = new KernelOomKill("2026-12-13T07:10:00+0000", 123, "foo", "global", null, "/user.slice", 1002, 1025, -900);
        var described = new KernelKillDescriber(_brokenReader, dropped: _dropped).Describe(kill);
        Assert.Null(described.Identity);
        Assert.Equal(kill.Pid, described.Pid);
        Assert.Equal(["kernel_kill_identity ArgumentNullException"], Logged());
    }

    private static readonly EarlyOomKill Kill = new("2026-01-01T00:00:00+0000", "SIGTERM", 5, "x", null);

    private sealed class BrokenTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("no clock");
    }

    [Theory]
    [InlineData("status_event")]
    [InlineData("service_event")]
    [InlineData("kill_event")]
    public void An_event_that_cannot_be_built_is_logged_under_its_own_place_only(string place)
    {
        var store = new EventStore(null, _time);
        var recorder = new EventRecorder(store, _brokenReader, () => null, null, null, new BrokenTime(), _dropped);
        var snapshot = new HealthSnapshot(Make(), HealthAssessor.Assess(Make(), Thresholds.Default), HealthStatus.Warn, T0);
        switch (place)
        {
            case "status_event": recorder.OnStatusChange(new HealthChange(HealthStatus.Ok, HealthStatus.Warn, snapshot)); break;
            case "service_event": recorder.OnServiceStart(snapshot); break;
            default: recorder.OnKill(Kill); break;
        }

        Assert.Equal([place + " InvalidOperationException"], Logged());
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void A_status_change_that_fails_before_the_store_is_logged_too()
    {
        var recorder = new EventRecorder(new EventStore(null, _time), _brokenReader, () => null, null, null, _time, _dropped);
        recorder.OnStatusChange(new HealthChange(HealthStatus.Ok, HealthStatus.Warn, null!));
        Assert.Equal(["status_event NullReferenceException"], Logged());
    }

    [Fact]
    public void Top_processes_and_the_event_is_kept()
    {
        var store = new EventStore(null, _time);
        new EventRecorder(store, _brokenReader, () => null, null, null, _time, _dropped).OnKill(Kill);
        Assert.Equal(["top_processes ArgumentNullException"], Logged());
        Assert.Equal(1, store.Count);
    }

    /// <summary>Prints the given lines, then stays open. <see cref="Done"/> once the last line was handled.</summary>
    private sealed class FakeJournal(params string[] lines) : IJournalProcess
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _next;
        public Task Done => _done.Task;
        public bool NoAccess => false;
        public event Action? NoAccessDetected { add { } remove { } }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            if (_next < lines.Length) return lines[_next++];
            _done.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }

        public void Kill() { }
        public void Dispose() { }
    }

    private static string EarlyOomLine(DateTimeOffset at, int pid) =>
        $"{at:yyyy-MM-ddTHH:mm:ss}+0000 vm earlyoom[1]: sending SIGTERM to process {pid} uid 0 \"x\": badness 1, VmRSS 7 MiB";

    [Fact]
    public async Task A_failing_callback_for_an_earlyoom_kill()
    {
        var journal = new FakeJournal(EarlyOomLine(T0, 5));
        using var follower = new EarlyOomJournalFollower(() => journal, _time, onKill: _ => throw new InvalidOperationException("x"), dropped: _dropped);
        follower.Start();
        await journal.Done.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(["earlyoom_kill InvalidOperationException"], Logged());
    }

    [Fact]
    public async Task A_failing_callback_for_a_kernel_kill()
    {
        var journal = new FakeJournal(At(T0, KernelLines.GlobalOomKill), At(T0, KernelLines.GlobalKilled));
        using var follower = new KernelOomFollower(() => journal, _time, onKill: _ => throw new InvalidOperationException("x"), dropped: _dropped);
        follower.Start();
        await journal.Done.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal(["kernel_kill InvalidOperationException"], Logged());
    }

    private static string At(DateTimeOffset at, string line) => at.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "+0000" + line[line.IndexOf(' ', StringComparison.Ordinal)..];

    // ---- the service ----

    /// <summary>A stdin that ends when the given task does.</summary>
    private sealed class StdinUntil(Task end) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await end.WaitAsync(cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData(LogLevel.Info, 0)]
    [InlineData(LogLevel.Debug, 3)]
    public void A_monitor_that_fails_at_every_sample_gets_one_line_and_its_text_only_at_debug(LogLevel level, int texts)
    {
        var (config, _) = SysMonConfig.Load([], _ => null);
        var output = new StringWriter();
        using var host = new ServerHost(config!, new Log(output, level), procRoot: null!, journalStarter: () => null);
        for (var i = 0; i < 3; i++) host.Monitor.Tick();

        var lines = output.ToString().Split('\n');
        Assert.EndsWith("level=warn msg=\"monitor error\" error=ArgumentNullException", Assert.Single(lines, l => l.Contains("level=warn", StringComparison.Ordinal)));
        Assert.Equal(texts, lines.Count(l => l.Contains("level=debug msg=\"monitor error text\" error=ArgumentNullException text=", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_new_kind_of_monitor_error_is_logged_at_once()
    {
        var (config, _) = SysMonConfig.Load([], _ => null);
        var output = new StringWriter();
        using var host = new ServerHost(config!, new Log(output, LogLevel.Info), journalStarter: () => null);
        host.Monitor.FirstSnapshot += _ => throw new IOException();
        host.Monitor.FirstSnapshot += _ => throw new TimeoutException();
        host.Monitor.Tick();
        Assert.Equal(["IOException", "TimeoutException"], output.ToString().Split('\n')
            .Where(l => l.Contains("msg=\"monitor error\"", StringComparison.Ordinal)).Select(l => l[(l.IndexOf("error=", StringComparison.Ordinal) + 6)..]));
    }

    [Fact]
    public async Task The_service_writes_a_warn_line_and_goes_on()
    {
        var now = DateTimeOffset.UtcNow;
        var journal = new FakeJournal(EarlyOomLine(now, 5), EarlyOomLine(now, 6));
        var kernel = new FakeJournal(At(now, KernelLines.GlobalOomKill), At(now, KernelLines.GlobalKilled));
        var (config, errors) = SysMonConfig.Load([], _ => null);
        Assert.Empty(errors);
        var output = new StringWriter();
        using var host = new ServerHost(config!, new Log(output, LogLevel.Info), procRoot: null!, journalStarter: () => journal, kernelJournalStarter: () => kernel);

        var exit = await host.RunAsync(new StdinUntil(Task.WhenAll(journal.Done, kernel.Done)), Stream.Null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        var lines = output.ToString().Split('\n').Where(l => l.Contains("error dropped", StringComparison.Ordinal)).Select(l => l[l.IndexOf("level", StringComparison.Ordinal)..]);
        Assert.Equal( // three kills, one line per place; the two journals are read at the same time
            ["level=warn msg=\"error dropped\" place=kernel_kill_identity error=ArgumentNullException",
             "level=warn msg=\"error dropped\" place=kill_identity error=ArgumentNullException",
             "level=warn msg=\"error dropped\" place=kill_lookup error=ArgumentNullException",
             "level=warn msg=\"error dropped\" place=top_processes error=ArgumentNullException"], lines.Order(StringComparer.Ordinal));
    }
}
