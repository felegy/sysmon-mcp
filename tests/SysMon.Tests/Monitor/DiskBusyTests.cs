using SysMon.Metrics;
using SysMon.Tests.Metrics;
using SysMon.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class DiskBusyAssessorTests
{
    private static Assessment A(Sample s, Thresholds? t = null, bool ioActive = false) =>
        HealthAssessor.Assess(s, t ?? Thresholds.Default, ioActive);

    private static DiskBusy Busy(double latest, double? max10 = null, double? max60 = null) =>
        new(latest, max10 ?? latest, max60 ?? max10 ?? latest);

    [Fact]
    public void Psi_high_and_disk_busy_warns()
    {
        var a = A(Make(ioFull: 90.9, busy: Busy(55)));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Contains("IO PSI full avg10=90.9 (> 10)", a.Reasons);
        Assert.Contains(HealthAssessor.IoAdvice, a.Reasons);
        Assert.False(a.IoPsiWithoutDiskActivity);
        Assert.Empty(a.Notes);
    }

    [Fact]
    public void Psi_high_and_disk_idle_is_ok_with_flag_and_note()
    {
        var a = A(Make(ioFull: 90.9, busy: Busy(0.34)));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        Assert.True(a.IoPsiWithoutDiskActivity);
        Assert.Equal(
            "IO PSI full avg10=90.9 but disks idle (busy 0.3% < 20%): likely io_uring or other non-disk waits; not counted",
            Assert.Single(a.Notes));
    }

    [Fact]
    public void Psi_low_and_disk_busy_is_ok_without_flag()
    {
        var a = A(Make(ioFull: 2, busy: Busy(99)));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.False(a.IoPsiWithoutDiskActivity);
        Assert.Empty(a.Notes);
    }

    [Theory]
    [InlineData(19.99, HealthStatus.Ok)]
    [InlineData(20, HealthStatus.Warn)]
    public void The_busy_threshold_is_inclusive(double busy, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(ioFull: 50, busy: Busy(busy))).Status);

    [Fact]
    public void Without_disk_data_the_psi_alone_decides_as_before()
    {
        var a = A(Make(ioFull: 90.9, busy: null));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.False(a.IoPsiWithoutDiskActivity);
        Assert.Empty(a.Notes);
    }

    [Fact]
    public void Avg10_rule_needs_activity_in_the_last_10_seconds_not_just_the_last_minute()
    {
        // avg10 high, idle for 10 s, but busy 30 s ago: the avg60 hold carries the warning.
        var held = A(Make(ioFull: 90, ioFull60: 80, busy: Busy(0, 0, 70)), ioActive: true);
        Assert.Equal(HealthStatus.Warn, held.Status);
        Assert.Contains(held.Reasons, r => r.StartsWith("IO PSI full avg60=80.0", StringComparison.Ordinal));

        // the same without avg60 above the limit: nothing holds it.
        var ok = A(Make(ioFull: 90, ioFull60: 5, busy: Busy(0, 0, 70)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, ok.Status);
        Assert.True(ok.IoPsiWithoutDiskActivity);
    }

    [Fact]
    public void Avg60_hold_bridges_a_short_idle_dip_during_sustained_load()
    {
        // avg10 dipped below the limit, avg60 still high, disk idle now but busy 15 s ago.
        var a = A(Make(ioFull: 4, ioFull60: 60, busy: Busy(0, 0, 90)), ioActive: true);
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Contains("IO PSI full avg60=60.0 (> 10), avg10=4.0", a.Reasons);
        Assert.Contains(HealthAssessor.IoAdvice, a.Reasons);
    }

    [Fact]
    public void Avg60_hold_is_not_taken_when_the_disks_were_idle_for_a_minute()
    {
        var a = A(Make(ioFull: 4, ioFull60: 60, busy: Busy(0.2, 0.5, 1)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.True(a.IoPsiWithoutDiskActivity);
        Assert.Equal(
            "IO PSI full avg60=60.0 but disks idle (busy 1.0% < 20%): likely io_uring or other non-disk waits; not counted",
            Assert.Single(a.Notes));
    }

    [Fact]
    public void Custom_threshold_applies()
    {
        var t = Thresholds.Default with { IoBusyMin = 0 };
        Assert.Equal(HealthStatus.Warn, A(Make(ioFull: 50, busy: Busy(0)), t).Status);
        var strict = Thresholds.Default with { IoBusyMin = 100 };
        Assert.Equal(HealthStatus.Ok, A(Make(ioFull: 50, busy: Busy(99.9)), strict).Status);
    }
}

public sealed class DiskBusyTrackerTests
{
    private static DiskIoSnapshot S(double seconds, long ticks) =>
        new(T0.AddSeconds(seconds), new Dictionary<string, long> { ["a"] = ticks });

    [Fact]
    public void First_observation_has_no_window()
    {
        var t = new DiskBusyTracker();
        Assert.Null(t.Observe(S(0, 0)));
        Assert.True(t.HasPrevious);
    }

    [Fact]
    public void Latest_and_maxima_follow_the_history()
    {
        var t = new DiskBusyTracker();
        t.Observe(S(0, 0));
        t.Observe(S(1, 800)); // 80 %
        for (var i = 2; i <= 20; i++) t.Observe(S(i, 800)); // idle
        var b = t.Observe(S(21, 800))!;
        Assert.Equal(0, b.Latest);
        Assert.Equal(0, b.Max10); // the busy window is 20 s old
        Assert.Equal(80, b.Max60, 6);

        var late = t.Observe(S(75, 800))!; // the busy window left the 60 s history
        Assert.Equal(0, late.Max60);
    }

    [Fact]
    public void Unreadable_diskstats_forgets_everything()
    {
        var t = new DiskBusyTracker();
        t.Observe(S(0, 0));
        t.Observe(S(1, 500));
        Assert.Null(t.Observe(null));
        Assert.False(t.HasPrevious);
        Assert.Null(t.Latest(T0.AddSeconds(1), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void Backwards_counter_gives_null_and_a_later_window_recovers()
    {
        var t = new DiskBusyTracker();
        t.Observe(S(0, 1000));
        Assert.Null(t.Observe(S(1, 10)));
        Assert.Equal(50, t.Observe(S(2, 510))!.Latest, 6);
    }

    [Fact]
    public void Latest_expires()
    {
        var t = new DiskBusyTracker();
        t.Observe(S(0, 0));
        t.Observe(S(1, 100));
        Assert.NotNull(t.Latest(T0.AddSeconds(3), TimeSpan.FromSeconds(3)));
        Assert.Null(t.Latest(T0.AddSeconds(5), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void Observations_closer_than_the_minimum_window_reuse_the_last_result()
    {
        var t = new DiskBusyTracker();
        t.Observe(S(0, 0));
        var first = t.Observe(S(1, 900))!;
        var again = t.Observe(S(1.05, 905))!;
        Assert.Equal(first, again);
    }
}

public sealed class DiskBusySamplerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-busy-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(T0);
    private long _ticks;
    private int _sleeps;
    private string _io = "some avg10=0.00 avg60=0.00 avg300=0.00 total=0\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n";

    public DiskBusySamplerTests()
    {
        var fixtures = Path.Combine(Fixture.Dir, "root");
        Directory.CreateDirectory(Path.Combine(_root, "proc", "1"));
        Directory.CreateDirectory(Path.Combine(_root, "proc", "pressure"));
        Directory.CreateDirectory(Path.Combine(_root, "sys", "block", "nvme0n1"));
        File.Copy(Path.Combine(fixtures, "proc", "meminfo"), Path.Combine(_root, "proc", "meminfo"));
        File.Copy(Path.Combine(fixtures, "proc", "1", "mountinfo"), Path.Combine(_root, "proc", "1", "mountinfo"));
        Write();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write()
    {
        File.WriteAllText(Path.Combine(_root, "proc", "pressure", "io"), _io);
        File.WriteAllText(Path.Combine(_root, "proc", "diskstats"),
            $" 259 0 nvme0n1 1 0 8 1 0 0 0 0 0 {_ticks} 1 0 0 0 0 0 0\n"
            + " 259 1 nvme0n1p1 1 0 8 1 0 0 0 0 0 999999 1 0 0 0 0 0 0\n"
            + " 252 0 zram0 1 0 8 1 0 0 0 0 0 999999 1 0 0 0 0 0 0\n");
    }

    private Sampler MakeSampler(long ticksPerSecond)
    {
        FakeFsStats stats = new(_ => new FsStat(4096, 1000, 250, 5000, 4000));
        return new Sampler(new MetricsReader(new ProcFs(_root), stats), _time, null, span =>
        {
            _sleeps++;
            _time.Advance(span);
            _ticks += ticksPerSecond * span.Milliseconds / 1000;
            Write();
        });
    }

    private void Pass(double seconds, long ticksPerSecond)
    {
        _time.Advance(TimeSpan.FromSeconds(seconds));
        _ticks += (long)(ticksPerSecond * seconds);
        Write();
    }

    private void SetIo(double avg10, double avg60)
    {
        _io = $"some avg10=0.00 avg60=0.00 avg300=0.00 total=0\nfull avg10={avg10:0.00} avg60={avg60:0.00} avg300=0.00 total=0\n";
        Write();
    }

    private HealthMonitor Monitor(Sampler s) =>
        new(s.Take, Thresholds.Default, new PeakRing(100), _time, calmSamplesRequired: 1);

    [Fact]
    public void Only_whole_disks_count_partitions_and_zram_are_ignored()
    {
        var s = MakeSampler(0).Take();
        Assert.Equal(0, s.DiskBusy!.Latest); // the 999999 ms of the partition and of zram0 are not used
        Assert.Equal(1, _sleeps);
    }

    [Fact]
    public void Idle_io_uring_like_machine_stays_ok_while_a_real_load_warns_and_holds()
    {
        var sampler = MakeSampler(0);
        var m = Monitor(sampler);
        SetIo(90, 90);

        // Idle disks, PSI 90: ok on every tick, including the first one (which measures its own window).
        for (var i = 0; i < 5; i++)
        {
            m.Tick();
            Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
            Assert.True(m.Current.Raw.IoPsiWithoutDiskActivity);
            Pass(1, 3);
        }

        // Real load: 90 % busy.
        for (var i = 0; i < 3; i++)
        {
            Pass(1, 900);
            m.Tick();
        }
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.False(m.Current.Raw.IoPsiWithoutDiskActivity);

        // The load stops, avg10 dips but avg60 stays high: still held for the next 60 s of history.
        SetIo(4, 60);
        for (var i = 0; i < 20; i++)
        {
            Pass(1, 0);
            m.Tick();
        }
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.Contains(m.Current.Raw.Reasons, r => r.StartsWith("IO PSI full avg60=", StringComparison.Ordinal));

        // A minute of idle disks later the old load has left the window: the hold is released.
        for (var i = 0; i < 70; i++)
        {
            Pass(1, 0);
            m.Tick();
        }
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.True(m.Current.Raw.IoPsiWithoutDiskActivity);
    }

    [Fact]
    public void Tool_call_reuses_a_fresh_monitor_observation_and_measures_itself_otherwise()
    {
        var sampler = MakeSampler(800);
        sampler.Take(); // monitor tick, first one measures (1 sleep)
        Pass(1, 800);
        sampler.Take();
        var sleeps = _sleeps;

        var viaMonitor = sampler.Take(freshDisks: false);
        Assert.Equal(sleeps, _sleeps);
        Assert.Equal(80, viaMonitor.DiskBusy!.Latest, 6);

        _time.Advance(TimeSpan.FromSeconds(30)); // the monitor went quiet
        var measured = sampler.Take(freshDisks: false);
        Assert.Equal(sleeps + 1, _sleeps);
        Assert.Equal(80, measured.DiskBusy!.Latest, 6);
        Assert.Equal(80, measured.DiskBusy.Max60, 6); // keeps the monitor's history in range
    }

    [Fact]
    public void Missing_diskstats_gives_null_and_never_sleeps()
    {
        File.Delete(Path.Combine(_root, "proc", "diskstats"));
        var sampler = MakeSampler(0);
        Assert.Null(sampler.Take().DiskBusy);
        Assert.Null(sampler.Take(freshDisks: true).DiskBusy);
        Assert.Equal(0, _sleeps);
    }

    [Fact]
    public void No_eligible_device_gives_null()
    {
        Directory.Delete(Path.Combine(_root, "sys", "block", "nvme0n1"));
        Assert.Null(MakeSampler(0).Take().DiskBusy);
    }
}
