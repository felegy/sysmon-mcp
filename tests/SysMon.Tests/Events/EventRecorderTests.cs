using SysMon.Events;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Tests.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Events;

public sealed class EventRecorderTests : IDisposable
{
    private const string DockerScope = "/system.slice/docker-eff86e7b774b0123456789abcdef0123456789abcdef0123456789abcdef0123.scope";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-evrec-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(T0);
    private readonly MetricsReader _reader;
    private readonly KillIdentifier _identifier;
    private readonly EventStore _store;

    public EventRecorderTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "etc"));
        File.WriteAllText(Path.Combine(_root, "etc", "passwd"), "root:x:0:0::/root:/bin/sh\nalice:x:1000:1000::/home/alice:/bin/sh\n");
        _reader = new MetricsReader(new ProcFs(_root));
        _identifier = new KillIdentifier(_reader, _time);
        _store = new EventStore(null, _time);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Proc(int pid, string name, int uid, long rssKb, string? cgroup = null, int ppid = 1)
    {
        var dir = Path.Combine(_root, "proc", pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "status"), $"Name:\t{name}\nPPid:\t{ppid}\nUid:\t{uid}\t{uid}\t{uid}\t{uid}\nVmRSS:\t{rssKb} kB\n");
        File.WriteAllText(Path.Combine(dir, "comm"), name + "\n");
        if (cgroup is not null) File.WriteAllText(Path.Combine(dir, "cgroup"), "0::" + cgroup + "\n");
    }

    private EventRecorder Recorder(Func<Sample?> sample, ContainerRateTracker? tracker = null) =>
        new(_store, _reader, sample, tracker, _identifier, _time);

    private static ContainerUsage Container(string id, long mem, long cpuUsec, long read = 0, long write = 0) =>
        new(id, "container", "docker", "/system.slice/docker-" + id + ".scope", mem, null, null, null, null, null, 1, cpuUsec, read, write, null, null, null, null);

    [Fact]
    public void A_status_change_records_an_event_with_the_snapshot()
    {
        for (var pid = 1; pid <= 7; pid++) Proc(100 + pid, "p" + pid, 1000, pid * 1024L * 100, pid == 7 ? DockerScope : null);
        var tracker = new ContainerRateTracker();
        tracker.Observe(T0, [Container("aaaaaaaaaaaa", 100L << 20, 0), Container("bbbbbbbbbbbb", 900L << 20, 0)]);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(_time.GetUtcNow(), [Container("aaaaaaaaaaaa", 100L << 20, 2_000_000), Container("bbbbbbbbbbbb", 900L << 20, 1_000_000, 4L << 20, 2L << 20)]);

        var monitor = new HealthMonitor(() => Make(availablePct: 8, swapFreePct: 60, some: 12.5, full: 4.25, ioFull: 3.5, cpuSome10: 1.5, at: _time.GetUtcNow()),
            Thresholds.Default, new PeakRing(10), _time);
        var recorder = Recorder(() => monitor.Current?.Sample, tracker);
        monitor.Changed += recorder.OnStatusChange;
        monitor.Tick();

        var e = Assert.Single(_store.Query(TimeSpan.FromHours(1), null, 10));
        Assert.Equal("status", e.Kind);
        Assert.Equal(("ok", "critical"), (e.From, e.To));
        Assert.NotEmpty(e.Reasons!);
        Assert.Null(e.Kill);
        var s = e.Snapshot;
        Assert.Equal(8, s.RamAvailablePct);
        Assert.Equal(60, s.SwapFreePct);
        Assert.Equal((12.5, 4.25, 3.5, 1.5), (s.PsiMemorySomeAvg10, s.PsiMemoryFullAvg10, s.PsiIoFullAvg10, s.PsiCpuSomeAvg10));
        Assert.Equal(5, s.TopProcesses.Count);
        Assert.Equal(["p7", "p6", "p5", "p4", "p3"], s.TopProcesses.Select(p => p.Name));
        Assert.Equal(7 * 100, s.TopProcesses[0].RssMib);
        Assert.Equal("eff86e7b774b", s.TopProcesses[0].ContainerId);
        Assert.Equal("docker-eff86e7b774b0123456789abcdef0123456789abcdef0123456789abcdef0123.scope", s.TopProcesses[0].Unit);
        Assert.Equal(1000, s.TopProcesses[0].Uid);
        Assert.Equal(["bbbbbbbbbbbb", "aaaaaaaaaaaa"], s.TopContainers.Select(c => c.Id));
        var big = s.TopContainers[0];
        Assert.Equal(900, big.MemoryCurrentMib);
        Assert.Equal(50, big.CpuPct);   // 1 s of CPU over 2 s
        Assert.Equal(2, big.IoReadMibPerSec);
        Assert.Equal(1, big.IoWriteMibPerSec);
        Assert.Equal(_time.GetUtcNow(), e.At);
    }

    [Fact]
    public void A_restart_reads_stop_then_start_and_the_start_carries_the_status_then_known()
    {
        var recorder = Recorder(() => null);
        // First run: ok -> critical, then a graceful stop while critical.
        var script = new[] { Make(availablePct: 50), Make(availablePct: 5) };
        var i = 0;
        var m1 = new HealthMonitor(() => script[Math.Min(i++, 1)], Thresholds.Default, new PeakRing(10), _time);
        m1.FirstSnapshot += recorder.OnServiceStart;
        m1.Changed += recorder.OnStatusChange;
        m1.Tick();
        _time.Advance(TimeSpan.FromSeconds(1));
        m1.Tick();
        _time.Advance(TimeSpan.FromSeconds(1));
        recorder.OnServiceStop(m1.Current);

        // The restarted service finds the host fine: its first sample is ok.
        _time.Advance(TimeSpan.FromSeconds(3));
        var m2 = new HealthMonitor(() => Make(availablePct: 50), Thresholds.Default, new PeakRing(10), _time);
        m2.FirstSnapshot += recorder.OnServiceStart;
        m2.Changed += recorder.OnStatusChange;
        m2.Tick();
        m2.Tick();   // only the first sample is a start

        var events = _store.Query(TimeSpan.FromHours(1), null, 20).Reverse().ToList();
        Assert.Equal(
            [("service", "start", "ok"), ("status", null, "critical"), ("service", "stop", "critical"), ("service", "start", "ok")],
            events.Select(e => (e.Kind, e.Service?.Action, e.To)));
        Assert.All(events.Where(e => e.Kind == "service"), e => Assert.Equal(AppInfo.Version, e.Service!.Version));
        Assert.Equal(["service", "service", "service"], _store.Query(TimeSpan.FromHours(1), "service", 20).Select(e => e.Kind));
    }

    [Fact]
    public void A_stop_without_any_sample_has_no_status_and_service_events_obey_the_rate_limit()
    {
        var recorder = Recorder(() => null);
        recorder.OnServiceStop(null);
        var e = Assert.Single(_store.Query(TimeSpan.FromHours(1), "service", 5));
        Assert.Equal(("stop", (string?)null), (e.Service!.Action, e.To));

        for (var n = 0; n < EventStore.MaxPerMinute + 5; n++) recorder.OnServiceStop(null);
        Assert.Equal(EventStore.MaxPerMinute, _store.Count);
        Assert.Equal(6, _store.DroppedTotal); // 66 stops in all, 60 recorded
    }

    [Fact]
    public void The_container_snapshot_carries_the_anon_and_file_split()
    {
        var tracker = new ContainerRateTracker();
        var row = Container("aaaaaaaaaaaa", 2000L << 20, 0) with { MemoryAnonBytes = 300L << 20, MemoryFileBytes = 1700L << 20 };
        tracker.Observe(T0, [row, Container("bbbbbbbbbbbb", 10L << 20, 0)]);
        var recorder = Recorder(() => null, tracker);
        recorder.OnKill(new EarlyOomKill("2026-12-10T12:15:06+0000", "SIGTERM", 5, "x", null));
        var c = _store.Query(TimeSpan.FromHours(1), null, 1)[0].Snapshot.TopContainers;
        Assert.Equal((300.0, 1700.0), (c[0].MemoryAnonMib, c[0].MemoryFileMib));
        Assert.Equal(((double?)null, (double?)null), (c[1].MemoryAnonMib, c[1].MemoryFileMib));
    }

    [Fact]
    public void The_container_snapshot_carries_the_throttled_share()
    {
        var tracker = new ContainerRateTracker();
        tracker.Observe(T0, [Container("aaaaaaaaaaaa", 2000L << 20, 0) with { CpuNrPeriods = 0, CpuNrThrottled = 0 }, Container("bbbbbbbbbbbb", 10L << 20, 0)]);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(_time.GetUtcNow(), [Container("aaaaaaaaaaaa", 2000L << 20, 0) with { CpuNrPeriods = 20, CpuNrThrottled = 5 }, Container("bbbbbbbbbbbb", 10L << 20, 0)]);
        var recorder = Recorder(() => null, tracker);
        recorder.OnKill(new EarlyOomKill("2026-12-10T12:15:06+0000", "SIGTERM", 5, "x", null));
        var c = _store.Query(TimeSpan.FromHours(1), null, 1)[0].Snapshot.TopContainers;
        Assert.Equal(((double?)25.0, (double?)null), (c[0].CpuThrottledPct, c[1].CpuThrottledPct));
    }

    [Fact]
    public void Every_effective_change_is_one_event_and_a_steady_status_none()
    {
        var script = new[] { Make(availablePct: 50), Make(availablePct: 5), Make(availablePct: 5), Make(availablePct: 50), Make(availablePct: 50) };
        var i = 0;
        var monitor = new HealthMonitor(() => script[Math.Min(i++, script.Length - 1)], Thresholds.Default, new PeakRing(10), _time, calmSamplesRequired: 2);
        var recorder = Recorder(() => monitor.Current?.Sample);
        monitor.Changed += recorder.OnStatusChange;
        for (var t = 0; t < 5; t++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            monitor.Tick();
        }

        var events = _store.Query(TimeSpan.FromHours(1), "status", 10);
        Assert.Equal([("critical", "ok"), ("ok", "critical")], events.Select(e => (e.From!, e.To!)));
    }

    [Fact]
    public void A_kill_records_who_it_was_and_the_last_sample()
    {
        Proc(900, "bash", 0, 1024, ppid: 1);
        Proc(4978, "chrome", 1000, 2048, DockerScope, ppid: 900);
        var kill = new EarlyOomKill("2026-12-10T12:15:06+0000", "SIGTERM", 4978, "chrome", 1661, 1000);
        _identifier.Record(kill);
        var recorder = Recorder(() => Make(availablePct: 6, some: 30, full: 10, at: T0));
        recorder.OnKill(kill);

        var e = Assert.Single(_store.Query(TimeSpan.FromHours(1), "kill", 10));
        Assert.Equal("kill", e.Kind);
        Assert.Null(e.From);
        Assert.Null(e.Reasons);
        var k = e.Kill!;
        Assert.Equal(("SIGTERM", 4978, "chrome", 1661L, 1000, "alice"), (k.Signal, k.Pid, k.Name, k.RssMib, k.Uid, k.User));
        Assert.Equal((900, "bash", DockerScope, "eff86e7b774b", "live"), (k.Ppid, k.Parent, k.Cgroup, k.ContainerId, k.IdentifiedBy));
        Assert.StartsWith("docker-eff86e7b774b", k.Unit);
        Assert.Equal(6, e.Snapshot.RamAvailablePct);
        Assert.Equal(30, e.Snapshot.PsiMemorySomeAvg10);
        Assert.Contains(e.Snapshot.TopProcesses, p => p.Name == "chrome");
    }

    [Fact]
    public void The_same_kill_seen_again_after_a_restart_is_not_recorded_twice()
    {
        var kill = new EarlyOomKill("2026-12-10T12:15:06+0000", "SIGKILL", 77, "x", null);
        var recorder = Recorder(() => null);
        recorder.OnKill(kill);
        recorder.OnKill(kill);
        Assert.Equal(1, _store.Count);
        var e = _store.Query(TimeSpan.FromHours(1), null, 1)[0];
        Assert.Null(e.Snapshot.RamAvailablePct); // no sample yet
        Assert.Null(e.Kill!.IdentifiedBy);
    }

    [Fact]
    public void A_scan_failure_does_not_lose_the_event()
    {
        var recorder = new EventRecorder(_store, new MetricsReader(new ProcFs(Path.Combine(_root, "missing"))), () => Make(), null, null, _time);
        recorder.OnKill(new EarlyOomKill(null, "SIGTERM", 5, "x", null));
        var e = Assert.Single(_store.Query(TimeSpan.FromHours(1), null, 5));
        Assert.Empty(e.Snapshot.TopProcesses);
        Assert.Equal(50, e.Snapshot.RamAvailablePct);
    }

    private sealed class FakeJournal : IJournalProcess
    {
        private readonly System.Threading.Channels.Channel<string> _lines = System.Threading.Channels.Channel.CreateUnbounded<string>();
        public bool NoAccess => false;
        public event Action? NoAccessDetected { add { } remove { } }
        public void Emit(string line) => _lines.Writer.TryWrite(line);
        public async Task<string?> ReadLineAsync(CancellationToken ct) =>
            await _lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false) && _lines.Reader.TryRead(out var l) ? l : null;
        public void Kill() => _lines.Writer.TryComplete();
        public void Dispose() { }
    }

    [Fact]
    public async Task Through_the_journal_follower_a_live_kill_is_recorded_and_the_replayed_backlog_is_not()
    {
        var journal = new FakeJournal();
        var recorder = Recorder(() => null);
        using var follower = new EarlyOomJournalFollower(() => journal, _time,
            onKill: k => { _identifier.Record(k); recorder.OnKill(k); });
        follower.Start();
        // T0 is 2026-01-01T00:00:00Z: one kill 3 hours old (backlog) and one 5 s old.
        journal.Emit("2025-12-31T21:00:00+0000 vm earlyoom[1]: sending SIGTERM to process 11 uid 0 \"old\": badness 1, VmRSS 5 MiB");
        journal.Emit("2025-12-31T23:59:55+0000 vm earlyoom[1]: sending SIGTERM to process 22 uid 0 \"new\": badness 1, VmRSS 7 MiB");
        journal.Emit("done");
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!(follower.TryGetLines(out var t) && t.EndsWith("done", StringComparison.Ordinal)))
        {
            Assert.True(DateTime.UtcNow < until, "journal lines not read in time");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        var e = Assert.Single(_store.Query(TimeSpan.FromHours(1), "kill", 10));
        Assert.Equal((22, "new", 7L), (e.Kill!.Pid, e.Kill.Name, e.Kill.RssMib));
    }

    [Fact]
    public async Task A_sigkill_after_the_sigterm_updates_the_event_in_memory_and_in_the_file()
    {
        var dir = Path.Combine(_root, "state");
        Directory.CreateDirectory(dir);
        Proc(22, "new", 0, 7 * 1024, DockerScope);
        var store = new EventStore(dir, _time);
        var recorder = new EventRecorder(store, _reader, () => null, null, _identifier, _time);
        var journal = new FakeJournal();
        using var follower = new EarlyOomJournalFollower(() => journal, _time,
            onKill: k => { _identifier.Record(k); recorder.OnKill(k); });
        follower.Start();
        journal.Emit("2025-12-31T23:59:50+0000 vm earlyoom[1]: sending SIGTERM to process 22 uid 0 \"new\": badness 1, VmRSS 7 MiB");
        journal.Emit("2025-12-31T23:59:52+0000 vm earlyoom[1]: sending SIGTERM to process 33 uid 0 \"other\": badness 1, VmRSS 7 MiB");
        journal.Emit("2025-12-31T23:59:56+0000 vm earlyoom[1]: sending SIGKILL to process 22 uid 0 \"new\": badness 1, VmRSS 6 MiB");
        journal.Emit("done");
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!(follower.TryGetLines(out var t) && t.EndsWith("done", StringComparison.Ordinal)))
        {
            Assert.True(DateTime.UtcNow < until, "journal lines not read in time");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        foreach (var s in new[] { store, new EventStore(dir, _time) }) // the second one reads the file
        {
            var kills = s.Query(TimeSpan.FromHours(1), "kill", 10).Select(e => e.Kill!).OrderBy(k => k.Pid).ToList();
            Assert.Equal([(22, "SIGKILL"), (33, "SIGTERM")], kills.Select(k => (k.Pid, k.Signal)));
            Assert.Equal(("2025-12-31T23:59:50+0000", 7L, "eff86e7b774b", "live"), (kills[0].At, kills[0].RssMib, kills[0].ContainerId, kills[0].IdentifiedBy));
        }
    }
}
