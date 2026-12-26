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

    private static DiskBusy Load(double busy, double queue, double? busy60 = null, double? queue60 = null) =>
        new(busy, busy, busy60 ?? busy, queue, queue, queue60 ?? queue);

    [Fact]
    public void Psi_high_and_disk_busy_warns()
    {
        var a = A(Make(ioFull: 90.9, busy: Busy(85)));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Contains("IO PSI full avg10=90.9 (> 20)", a.Reasons);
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
            "IO PSI full avg10=90.9 but no disk congestion in the last 10 s (busy 0.3% < 80%): not counted (io_uring waits or a finished load decaying)",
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
    [InlineData(79.99, HealthStatus.Ok)]
    [InlineData(80, HealthStatus.Warn)]
    public void The_busy_threshold_is_inclusive(double busy, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(ioFull: 50, busy: Load(busy, 0.1))).Status);

    [Theory]
    [InlineData(0.99, HealthStatus.Ok)]
    [InlineData(1, HealthStatus.Warn)]
    [InlineData(6.5, HealthStatus.Warn)]
    public void The_queue_threshold_is_inclusive(double queue, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(ioFull: 50, busy: Load(30, queue))).Status);

    [Fact]
    public void Psi_high_with_a_queue_at_the_limit_warns_even_at_low_utilisation()
    {
        var a = A(Make(ioFull: 90.9, busy: Load(12, 1.4)));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.False(a.IoPsiWithoutDiskActivity);
    }

    [Fact]
    public void Psi_high_with_a_modest_nvme_load_is_ok_with_a_note_naming_queue_and_busy()
    {
        // The host trace: PSI 91 from io_uring waiters, a container reading 14 MiB/s, NVMe 30% busy, queue 0.4.
        var a = A(Make(ioFull: 91.1, busy: Load(30, 0.4)));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        Assert.True(a.IoPsiWithoutDiskActivity);
        Assert.Equal(
            "IO PSI full avg10=91.1 but no disk congestion in the last 10 s (queue 0.4 < 1, busy 30.0% < 80%): not counted (io_uring waits or a finished load decaying)",
            Assert.Single(a.Notes));
    }

    [Fact]
    public void The_note_never_rounds_a_value_up_to_its_limit()
    {
        var a = A(Make(ioFull: 90, busy: Load(79.96, 0.999)));
        Assert.Contains("queue 0.99 < 1, busy 79.9% < 80%", Assert.Single(a.Notes));
    }

    [Fact]
    public void Psi_high_with_high_utilisation_warns_even_with_a_shallow_queue()
    {
        Assert.Equal(HealthStatus.Warn, A(Make(ioFull: 90.9, busy: Load(95, 0.3))).Status);
    }

    [Fact]
    public void Without_a_queue_figure_utilisation_alone_decides()
    {
        Assert.Equal(HealthStatus.Ok, A(Make(ioFull: 90, busy: Busy(30))).Status);
        Assert.Equal(HealthStatus.Warn, A(Make(ioFull: 90, busy: Busy(85))).Status);
        var note = Assert.Single(A(Make(ioFull: 90, busy: Busy(30))).Notes);
        Assert.DoesNotContain("queue", note);
    }

    [Fact]
    public void Avg60_hold_needs_congestion_now_and_without_it_does_not_hold()
    {
        // busy 30% but queue 1.4 now (the gate holds): avg10 dipped, avg60 high, warning in effect -> held
        var held = A(Make(ioFull: 4, ioFull60: 60, busy: new DiskBusy(30, 30, 40, 1.4, 1.4, 2.0)), ioActive: true);
        Assert.Equal(HealthStatus.Warn, held.Status);
        Assert.Contains("IO PSI full avg60=60.0 (> 20), avg10=4.0", held.Reasons);

        // congested 30 s ago (peak queue 2.0) but not now (busy 30%, queue 0.4): the hold no longer applies, silently
        var idleNow = A(Make(ioFull: 4, ioFull60: 60, busy: new DiskBusy(30, 30, 40, 0.4, 0.4, 2.0)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, idleNow.Status);
        Assert.Empty(idleNow.Reasons);
        Assert.Empty(idleNow.Notes);

        // not congested for a whole minute: not counted, with the 60 s note
        var released = A(Make(ioFull: 4, ioFull60: 60, busy: Load(30, 0.4, 70, 0.9)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, released.Status);
        Assert.True(released.IoPsiWithoutDiskActivity);
        Assert.Equal(
            "IO PSI full avg60=60.0 but no disk congestion in the last 60 s (peak 10 s queue 0.9 < 1, peak busy 70.0% < 80%): not counted (io_uring waits or a finished load decaying)",
            Assert.Single(released.Notes));
    }

    [Fact]
    public void Avg60_hold_does_not_re_arm_a_warning_that_is_not_active()
    {
        var a = A(Make(ioFull: 4, ioFull60: 60, busy: Load(0, 0, 90, 5)), ioActive: false);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
    }

    [Fact]
    public void Without_disk_data_the_psi_alone_decides_as_before()
    {
        var a = A(Make(ioFull: 90.9, busy: null));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.False(a.IoPsiWithoutDiskActivity);
        Assert.Empty(a.Notes);
    }

    [Fact]
    public void Avg10_rule_and_the_hold_need_congestion_in_the_last_10_seconds_not_just_the_last_minute()
    {
        // avg10 high, idle for 10 s, but busy 30 s ago: neither the avg10 rule nor the avg60 hold counts it any more.
        var idle = A(Make(ioFull: 90, ioFull60: 80, busy: Busy(0, 0, 90)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, idle.Status);
        Assert.DoesNotContain(idle.Reasons, r => r.StartsWith("IO PSI", StringComparison.Ordinal));
        Assert.True(idle.IoPsiWithoutDiskActivity);

        // the same without avg60 above the limit.
        var ok = A(Make(ioFull: 90, ioFull60: 5, busy: Busy(0, 0, 70)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, ok.Status);
        Assert.True(ok.IoPsiWithoutDiskActivity);
    }

    [Fact]
    public void Avg60_hold_does_not_bridge_an_idle_disk_during_sustained_load()
    {
        // avg10 dipped below the limit, avg60 still high, disk idle now but busy 15 s ago: the warning is not held.
        var a = A(Make(ioFull: 4, ioFull60: 60, busy: Busy(0, 0, 90)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        Assert.False(a.IoWarning);
    }

    [Fact]
    public void Avg60_hold_is_not_taken_when_the_disks_were_idle_for_a_minute()
    {
        var a = A(Make(ioFull: 4, ioFull60: 60, busy: Busy(0.2, 0.5, 1)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.True(a.IoPsiWithoutDiskActivity);
        Assert.Equal(
            "IO PSI full avg60=60.0 but no disk congestion in the last 60 s (peak busy 1.0% < 80%): not counted (io_uring waits or a finished load decaying)",
            Assert.Single(a.Notes));
    }

    [Fact]
    public void Custom_thresholds_apply_and_both_at_zero_turn_the_gate_off()
    {
        var off = Thresholds.Default with { IoBusyMin = 0, IoQueueMin = 0 };
        Assert.Equal(HealthStatus.Warn, A(Make(ioFull: 50, busy: Load(0, 0)), off).Status);
        // a single limit at 0 only disables its own criterion
        var queueOnly = Thresholds.Default with { IoBusyMin = 0 };
        Assert.Equal(HealthStatus.Ok, A(Make(ioFull: 50, busy: Load(100, 0.5)), queueOnly).Status);
        Assert.Equal(HealthStatus.Warn, A(Make(ioFull: 50, busy: Load(0, 1.5)), queueOnly).Status);
        var strict = Thresholds.Default with { IoBusyMin = 100, IoQueueMin = 50 };
        Assert.Equal(HealthStatus.Ok, A(Make(ioFull: 50, busy: Load(99.9, 20)), strict).Status);
    }
}

public sealed class DiskBusyTrackerTests
{
    private static DiskIoSnapshot S(double seconds, long ticks) =>
        new(T0.AddSeconds(seconds), new Dictionary<string, long> { ["a"] = ticks });

    private static DiskIoSnapshot Q(double seconds, long ticks, long weighted) =>
        new(T0.AddSeconds(seconds), new Dictionary<string, long> { ["a"] = ticks }, new Dictionary<string, long> { ["a"] = weighted });

    /// <summary>Idle observations every second from 0 to <paramref name="until"/> (counters stay at 0).</summary>
    private static DiskBusyTracker Idle(int until)
    {
        var t = new DiskBusyTracker();
        for (var i = 0; i <= until; i++) t.Observe(Q(i, 0, 0));
        return t;
    }

    [Fact]
    public void First_observation_has_no_window()
    {
        var t = new DiskBusyTracker();
        Assert.Null(t.Observe(S(0, 0)));
        Assert.True(t.HasPrevious);
    }

    [Fact]
    public void With_less_than_3_seconds_of_history_the_newest_short_window_is_used()
    {
        var t = new DiskBusyTracker();
        t.Observe(S(0, 0));
        var b = t.Observe(S(1, 800))!;
        Assert.Equal(80, b.Latest, 6);
        Assert.Equal(1, b.WindowSeconds!.Value, 6);
    }

    [Fact]
    public void With_3_to_10_seconds_of_history_the_oldest_observation_is_the_basis()
    {
        var t = new DiskBusyTracker();
        t.Observe(S(0, 0));
        t.Observe(S(1, 800));
        for (var i = 2; i <= 5; i++) t.Observe(S(i, 800));
        var b = t.Observe(S(6, 800))!;
        Assert.Equal(800.0 / 6000 * 100, b.Latest, 6); // 800 ms of I/O in the 6 s since the first observation
        Assert.Equal(6, b.WindowSeconds!.Value, 6);
    }

    [Fact]
    public void A_short_burst_averages_below_one_over_10_seconds_and_sustained_load_stays_above()
    {
        var burst = Idle(15);
        burst.Observe(Q(16, 200, 6000)); // 1 s window: queue 6, but only the last of ten seconds
        var b = burst.Observe(Q(17, 200, 6000))!;
        Assert.Equal(0.6, b.QueueLatest!.Value, 6);   // 6000 weighted ms over the 10 s since t=7
        Assert.Equal(0.6, b.QueueMax10!.Value, 6);
        Assert.Equal(10, b.WindowSeconds!.Value, 6);
        Assert.True(b.QueueMax60 < 1);

        var sustained = Idle(15);
        DiskBusy? last = null;
        for (var i = 1; i <= 12; i++) last = sustained.Observe(Q(15 + i, 900 * i, 1500 * i));
        Assert.Equal(1.5, last!.QueueLatest!.Value, 6);  // 1500 weighted ms per second
        Assert.Equal(90, last.Latest, 6);
    }

    [Fact]
    public void The_burst_leaves_the_rolling_average_after_10_seconds_but_stays_in_the_60_second_maximum()
    {
        var t = Idle(15);
        t.Observe(Q(16, 200, 6000));
        DiskBusy? b = null;
        for (var i = 17; i <= 40; i++) b = t.Observe(Q(i, 200, 6000));
        Assert.Equal(0, b!.QueueLatest!.Value, 6);       // the burst second is more than 10 s behind
        Assert.Equal(0, b.QueueMax10!.Value, 6);
        Assert.Equal(0.6, b.QueueMax60!.Value, 6);       // the highest rolling 10 s average of the last minute
        Assert.Equal(2, b.Max60, 6);                     // 200 ms in 10 s, same idea for utilisation

        b = t.Observe(Q(100, 200, 6000))!;               // a minute later the maximum has expired
        Assert.Equal(0, b.QueueMax60!.Value, 6);
    }

    [Fact]
    public void The_hold_figure_is_the_maximum_of_the_rolling_averages_within_60_seconds()
    {
        // 40 s of sustained load (queue 2), then idle: at t=70 the load ended 30 s ago, and a 10 s window inside it was >= 1.
        var t = new DiskBusyTracker();
        long w = 0;
        for (var i = 0; i <= 40; i++) { t.Observe(Q(i, 0, w)); w += 2000; }
        DiskBusy? b = null;
        for (var i = 41; i <= 70; i++) b = t.Observe(Q(i, 0, w));
        Assert.Equal(0, b!.QueueLatest!.Value, 6);
        Assert.True(b.QueueMax60 >= 1.99);
    }

    [Fact]
    public void Snapshots_without_weighted_counters_give_no_queue_figures()
    {
        var t = new DiskBusyTracker();
        t.Observe(S(0, 0));
        var b = t.Observe(S(1, 500))!;
        Assert.Null(b.QueueLatest);
        Assert.Null(b.QueueMax10);
        Assert.Null(b.QueueMax60);
    }

    [Fact]
    public void A_backwards_weighted_counter_drops_only_the_queue_figure()
    {
        var t = new DiskBusyTracker();
        t.Observe(Q(0, 0, 5000));
        var b = t.Observe(Q(1, 500, 10))!;
        Assert.Equal(50, b.Latest, 6);
        Assert.Null(b.QueueLatest);
    }

    [Fact]
    public void Combine_uses_the_measured_window_and_keeps_the_60_second_maximum_of_the_history()
    {
        var t = Idle(15);
        t.Observe(Q(16, 200, 6000));
        var c = t.Combine(T0.AddSeconds(17), 5, 0.5, 2);
        Assert.Equal(5, c.Latest);
        Assert.Equal(5, c.Max10);
        Assert.Equal(0.5, c.QueueMax10!.Value);
        Assert.Equal(0.6, c.QueueMax60!.Value, 6);
        Assert.Equal(2, c.WindowSeconds);
        Assert.Null(t.Combine(T0.AddSeconds(17), 5, null, 2).QueueLatest);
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
    public void Backwards_counter_gives_null_resets_the_history_and_a_later_window_recovers()
    {
        var t = new DiskBusyTracker();
        for (var i = 0; i <= 12; i++) t.Observe(Q(i, 1000 + i, 0));
        Assert.Null(t.Observe(Q(13, 10, 0)));
        Assert.Equal(50, t.Observe(Q(14, 510, 0))!.Latest, 6);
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
    private long _weighted;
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
            $" 259 0 nvme0n1 1 0 8 1 0 0 0 0 0 {_ticks} {_weighted} 0 0 0 0 0 0\n"
            + " 259 1 nvme0n1p1 1 0 8 1 0 0 0 0 0 999999 1 0 0 0 0 0 0\n"
            + " 252 0 zram0 1 0 8 1 0 0 0 0 0 999999 1 0 0 0 0 0 0\n");
    }

    private Sampler MakeSampler(long ticksPerSecond, long weightedPerSecond = 0)
    {
        FakeFsStats stats = new(_ => new FsStat(4096, 1000, 250, 5000, 4000));
        return new Sampler(new MetricsReader(new ProcFs(_root), stats), _time, null, span =>
        {
            _sleeps++;
            _time.Advance(span);
            _ticks += ticksPerSecond * (long)span.TotalMilliseconds / 1000;
            _weighted += weightedPerSecond * (long)span.TotalMilliseconds / 1000;
            Write();
        });
    }

    private void Pass(double seconds, long ticksPerSecond, long weightedPerSecond = 0)
    {
        _time.Advance(TimeSpan.FromSeconds(seconds));
        _ticks += (long)(ticksPerSecond * seconds);
        _weighted += (long)(weightedPerSecond * seconds);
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

        // Real load: 90 % busy, long enough to dominate the 10 s average.
        for (var i = 0; i < 12; i++)
        {
            Pass(1, 900);
            m.Tick();
        }
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.False(m.Current.Raw.IoPsiWithoutDiskActivity);

        // The load stops, avg10 dips but avg60 stays high: held only while the 10 s disk average is still congested
        // (the first second after the stop), then the idle disk ends the hold and the calm samples clear the warning.
        SetIo(4, 60);
        Pass(1, 0);
        m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.Contains(m.Current.Raw.Reasons, r => r.StartsWith("IO PSI full avg60=", StringComparison.Ordinal));
        for (var i = 0; i < 19; i++)
        {
            Pass(1, 0);
            m.Tick();
        }
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.False(m.Current.Raw.IoWarning);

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
    public void Host_trace_constant_psi_with_modest_nvme_blips_stays_ok_and_a_vm_style_load_warns_and_clears()
    {
        var sampler = MakeSampler(0);
        var changes = new List<HealthChange>();
        var m = Monitor(sampler);
        m.Changed += changes.Add;
        SetIo(90, 90);

        // The host: PSI ~90 all the time, now and then a modest read (30% busy, queue 0.4) for a few seconds.
        for (var round = 0; round < 12; round++)
        {
            for (var i = 0; i < 3; i++)
            {
                Pass(1, 300, 400);
                m.Tick();
                Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
            }
            for (var i = 0; i < 7; i++)
            {
                Pass(1, 3, 3);
                m.Tick();
                Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
            }
        }
        Assert.Empty(changes);
        Assert.True(m.Current!.Raw.IoPsiWithoutDiskActivity);

        // VM-style load: disk ~100% busy with a deep queue, for two minutes.
        for (var i = 0; i < 120; i++)
        {
            Pass(1, 1000, 6000);
            m.Tick();
        }
        Assert.Equal(HealthStatus.Warn, m.Current.Effective);
        Assert.Equal(6, sampler.Take(freshDisks: false).DiskBusy!.QueueLatest!.Value, 1);

        // Load over, PSI decays, the disk idles: the warning clears.
        SetIo(2, 8);
        for (var i = 0; i < 70; i++)
        {
            Pass(1, 0);
            m.Tick();
        }
        Assert.Equal(HealthStatus.Ok, m.Current.Effective);
        Assert.Equal(2, changes.Count);
        Assert.Equal((HealthStatus.Ok, HealthStatus.Warn), (changes[0].From, changes[0].To));
        Assert.Equal((HealthStatus.Warn, HealthStatus.Ok), (changes[1].From, changes[1].To));
    }

    [Fact]
    public void A_short_deep_burst_on_a_constant_psi_host_causes_no_transition()
    {
        var m = Monitor(MakeSampler(0));
        var changes = new List<HealthChange>();
        m.Changed += changes.Add;
        SetIo(90, 90);
        for (var i = 0; i < 20; i++) { Pass(1, 3, 3); m.Tick(); }
        Pass(1, 1000, 6000); // a whole second at queue 6 and 100% busy (worse than a 0.2 s burst)
        m.Tick();
        for (var i = 0; i < 40; i++)
        {
            Pass(1, 3, 3);
            m.Tick();
            Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        }
        Assert.Empty(changes);
    }

    [Fact]
    public void A_queue_only_load_warns_without_high_utilisation()
    {
        var m = Monitor(MakeSampler(0));
        SetIo(90, 90);
        for (var i = 0; i < 12; i++)
        {
            Pass(1, 400, 3000); // 40% busy but 3 requests in flight on average
            m.Tick();
        }
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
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

        // The monitor is late (a long interval, a stalled tick): one read against its observations, no 2 s sleep, because a
        // hook allows a health call only 1 s.
        Pass(5, 200);
        var measured = sampler.Take(freshDisks: false);
        Assert.Equal(sleeps, _sleeps);
        Assert.InRange(measured.DiskBusy!.Latest, 20, 40);
        Assert.InRange(measured.DiskBusy.WindowSeconds!.Value, 5, 7);
        Assert.Equal(80, measured.DiskBusy.Max60, 6); // keeps the monitor's history in range
    }

    [Fact]
    public void Without_a_monitor_a_tool_call_measures_its_own_window()
    {
        var sampler = MakeSampler(800);
        Assert.Equal(80, sampler.Take(freshDisks: false).DiskBusy!.Latest, 6);
        Assert.Equal(1, _sleeps);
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

public sealed class BottomLayerDeviceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-layers-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Block(string name, params string[]? slaves)
    {
        var dir = Path.Combine(_root, "sys", "block", name);
        Directory.CreateDirectory(dir);
        if (slaves is null) return; // no slaves directory at all
        Directory.CreateDirectory(Path.Combine(dir, "slaves"));
        foreach (var s in slaves) File.WriteAllText(Path.Combine(dir, "slaves", s), ""); // stands in for the symlink
    }

    [Fact]
    public void Only_bottom_layer_devices_count_stacked_ones_are_excluded()
    {
        Block("nvme0n1");                      // no slaves directory: kept
        Block("sdb", []);                      // empty slaves directory: kept
        Block("dm-0", "nvme0n1p3");            // dm-crypt on a partition: excluded
        Block("md0", "sdc", "sdd");            // md raid: excluded
        Directory.CreateDirectory(Path.Combine(_root, "proc"));
        File.WriteAllText(Path.Combine(_root, "proc", "diskstats"),
            " 259 0 nvme0n1 1 0 8 1 0 0 0 0 0 100 10 0 0 0 0 0 0\n"
            + " 8 16 sdb 1 0 8 1 0 0 0 0 0 200 20 0 0 0 0 0 0\n"
            + " 253 0 dm-0 1 0 8 1 0 0 0 0 0 999999 999999 0 0 0 0 0 0\n"
            + " 9 0 md0 1 0 8 1 0 0 0 0 0 999999 999999 0 0 0 0 0 0\n");

        var snap = new MetricsReader(new ProcFs(_root)).DiskIo(T0)!;
        Assert.Equal(["nvme0n1", "sdb"], snap.TicksByDevice.Keys.Order());
        Assert.Equal(["nvme0n1", "sdb"], snap.WeightedByDevice!.Keys.Order());
    }

    [Fact]
    public void A_host_with_only_a_stacked_device_over_missing_members_still_has_its_member()
    {
        Block("nvme0n1");
        Block("dm-0", "nvme0n1p3");
        Directory.CreateDirectory(Path.Combine(_root, "proc"));
        File.WriteAllText(Path.Combine(_root, "proc", "diskstats"),
            " 259 0 nvme0n1 1 0 8 1 0 0 0 0 0 5 5 0 0 0 0 0 0\n 253 0 dm-0 1 0 8 1 0 0 0 0 0 9 9 0 0 0 0 0 0\n");
        Assert.Equal("nvme0n1", Assert.Single(new MetricsReader(new ProcFs(_root)).DiskIo(T0)!.TicksByDevice.Keys));
    }

    [Fact]
    public void Only_stacked_devices_means_no_eligible_device()
    {
        Block("dm-0", "nvme0n1p3");
        Directory.CreateDirectory(Path.Combine(_root, "proc"));
        File.WriteAllText(Path.Combine(_root, "proc", "diskstats"), " 253 0 dm-0 1 0 8 1 0 0 0 0 0 9 9 0 0 0 0 0 0\n");
        Assert.Null(new MetricsReader(new ProcFs(_root)).DiskIo(T0));
    }
}
