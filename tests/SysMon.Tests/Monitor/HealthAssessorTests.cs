using SysMon.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class HealthAssessorTests
{
    private static Assessment A(Sample s, Thresholds? t = null, bool ioActive = false) =>
        HealthAssessor.Assess(s, t ?? Thresholds.Default, ioActive);

    [Fact]
    public void Healthy_sample_is_ok_without_reasons()
    {
        var a = A(Make());
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
    }

    [Theory]
    [InlineData(20.0, HealthStatus.Ok)]
    [InlineData(19.95, HealthStatus.Warn)]
    [InlineData(10.0, HealthStatus.Warn)]
    [InlineData(9.9, HealthStatus.Critical)]
    [InlineData(0.0, HealthStatus.Critical)]
    public void Ram_boundaries(double pct, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(availablePct: pct)).Status);

    [Fact]
    public void Ram_critical_reason_text()
    {
        var a = A(Make(availablePct: 8.3));
        Assert.Equal("RAM available 8.3% (< 10%)", a.Reasons[0]);
    }

    [Fact]
    public void Ram_warn_reason_text()
    {
        var a = A(Make(availablePct: 15));
        Assert.Equal("RAM available 15.0% (< 20%)", a.Reasons[0]);
    }

    [Theory]
    [InlineData(19.95, "RAM available 19.9% (< 20%)")]
    [InlineData(9.99, "RAM available 9.9% (< 10%)")]
    [InlineData(8.3, "RAM available 8.3% (< 10%)")]
    public void Ram_reason_never_rounds_up_to_the_threshold(double pct, string expected) =>
        Assert.Equal(expected, A(Make(availablePct: pct)).Reasons[0]);

    [Fact]
    public void Swap_reason_never_rounds_up_to_the_threshold() =>
        Assert.Equal("swap free 14.9% (< 15%)", A(Make(availablePct: 30, swapFreePct: 14.99)).Reasons[0]);

    [Theory]
    [InlineData(10.01, "memory PSI full avg10=10.1 (> 10)")]
    [InlineData(31.05, "memory PSI full avg10=31.1 (> 10)")]
    public void Psi_full_reason_never_rounds_down_to_the_threshold(double avg, string expected) =>
        Assert.Equal(expected, A(Make(full: avg)).Reasons[0]);

    [Fact]
    public void Psi_some_reason_never_rounds_down_to_the_threshold() =>
        Assert.Equal("memory PSI some avg10=20.1 (> 20)", A(Make(some: 20.04, full: 0)).Reasons[0]);

    [Theory]
    [InlineData(15.0, HealthStatus.Ok)]
    [InlineData(14.9, HealthStatus.Warn)]
    public void Swap_boundaries(double pct, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(availablePct: 30, swapFreePct: pct)).Status);

    [Fact]
    public void Swap_reason_text()
    {
        var a = A(Make(availablePct: 30, swapFreePct: 12.0));
        Assert.Equal("swap free 12.0% (< 15%)", a.Reasons[0]);
    }

    [Fact]
    public void No_swap_is_not_a_problem()
    {
        var a = A(Make(swapFreePct: null));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
    }

    [Theory]
    [InlineData(10.0, HealthStatus.Ok)]
    [InlineData(10.1, HealthStatus.Critical)]
    public void Psi_full_boundaries(double avg, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(full: avg)).Status);

    [Theory]
    [InlineData(20.0, HealthStatus.Ok)]
    [InlineData(20.1, HealthStatus.Warn)]
    public void Psi_some_boundaries(double avg, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(some: avg)).Status);

    [Fact]
    public void Psi_full_reason_wins_over_some()
    {
        var a = A(Make(some: 90, full: 31.1));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Equal("memory PSI full avg10=31.1 (> 10)", a.Reasons[0]);
        Assert.DoesNotContain(a.Reasons, r => r.Contains("some"));
    }

    [Fact]
    public void Psi_some_reason_text()
    {
        var a = A(Make(some: 25.0, full: 0));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal("memory PSI some avg10=25.0 (> 20)", a.Reasons[0]);
    }

    [Fact]
    public void Status_is_the_max_and_reasons_follow_rule_order()
    {
        var a = A(Make(availablePct: 15, swapFreePct: 12, some: 5, full: 31.1));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Equal(
        [
            "RAM available 15.0% (< 20%)",
            "swap free 12.0% (< 15%)",
            "memory PSI full avg10=31.1 (> 10)",
            HealthAssessor.Advice,
        ], a.Reasons);
    }

    [Fact]
    public void Advice_is_last_and_only_when_not_ok()
    {
        Assert.DoesNotContain(HealthAssessor.Advice, A(Make()).Reasons);
        Assert.DoesNotContain(HealthAssessor.Advice, A(Make(memory: false)).Reasons);

        var warn = A(Make(availablePct: 15));
        Assert.Equal(HealthAssessor.Advice, warn.Reasons[^1]);
        Assert.Equal(1, warn.Reasons.Count(r => r == HealthAssessor.Advice));
        Assert.Equal(
            "reduce parallel containers/jobs",
            HealthAssessor.Advice);
    }

    [Fact]
    public void Null_meminfo_adds_reason_and_keeps_ok()
    {
        var a = A(Make(memory: false));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Equal(["meminfo unavailable"], a.Reasons);
    }

    [Fact]
    public void Null_meminfo_still_evaluates_psi()
    {
        var a = A(Make(memory: false, full: 50));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Equal("meminfo unavailable", a.Reasons[0]);
        Assert.Equal(HealthAssessor.Advice, a.Reasons[^1]);
    }

    [Fact]
    public void A_kernel_without_psi_gets_a_note_and_the_other_rules_still_work()
    {
        var a = A(Make(psi: false));
        Assert.Equal((HealthStatus.Ok, HealthAssessor.NoPressureNote), (a.Status, Assert.Single(a.Notes)));
        var low = A(Make(availablePct: 5, psi: false));
        Assert.Equal((HealthStatus.Critical, HealthAssessor.NoPressureNote), (low.Status, Assert.Single(low.Notes)));
        Assert.Empty(A(Make()).Notes);
        Assert.Empty(A(Make(psi: false, ioFull: 0)).Notes);
        Assert.Empty(A(Make(psi: false, cpuSome10: 0)).Notes);
    }

    [Fact]
    public void Null_psi_or_null_lines_give_no_reason()
    {
        Assert.Empty(A(Make(psi: false)).Reasons);
        Assert.Empty(A(Make(some: null, full: null)).Reasons);
        Assert.Equal(HealthStatus.Warn, A(Make(some: 50, full: null)).Status);
    }

    [Fact]
    public void Custom_thresholds_apply()
    {
        var t = new Thresholds(RamWarnPct: 50, RamCritPct: 40, SwapWarnPct: 90, PsiSomeWarn: 1, PsiFullCrit: 2);
        Assert.Equal(HealthStatus.Warn, A(Make(availablePct: 45), t).Status);
        Assert.Equal(HealthStatus.Critical, A(Make(availablePct: 35), t).Status);
        Assert.Equal("RAM available 35.0% (< 40%)", A(Make(availablePct: 35), t).Reasons[0]);
        Assert.Equal(HealthStatus.Warn, A(Make(swapFreePct: 80), t).Status);
        Assert.Equal(HealthStatus.Warn, A(Make(some: 1.5), t).Status);
        Assert.Equal(HealthStatus.Critical, A(Make(full: 2.5), t).Status);
    }

    [Fact]
    public void Wire_names()
    {
        Assert.Equal("ok", HealthStatus.Ok.ToWire());
        Assert.Equal("warn", HealthStatus.Warn.ToWire());
        Assert.Equal("critical", HealthStatus.Critical.ToWire());
        Assert.True(HealthStatus.Critical > HealthStatus.Warn && HealthStatus.Warn > HealthStatus.Ok);
    }

    [Theory]
    [InlineData(20.0, HealthStatus.Ok)]
    [InlineData(20.04, HealthStatus.Warn)]
    [InlineData(10.04, HealthStatus.Ok)]
    [InlineData(4.4, HealthStatus.Ok)]
    [InlineData(99.0, HealthStatus.Warn)]
    public void Io_full_boundary_is_strictly_greater_and_never_critical(double full, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(ioFull: full)).Status);

    [Fact]
    public void Io_reason_rounds_up_and_carries_io_advice_only()
    {
        var a = A(Make(ioFull: 20.04));
        Assert.Equal(["IO PSI full avg10=20.1 (> 20)", HealthAssessor.IoAdvice], a.Reasons);
        Assert.Equal("reduce parallel disk-heavy work (image pulls, layer extraction, builds)", HealthAssessor.IoAdvice);
    }

    [Fact]
    public void Io_psi_missing_or_without_full_line_is_skipped()
    {
        Assert.Empty(A(Make(ioFull: null)).Reasons);
        var s = Make() with { IoPressure = new SysMon.Metrics.PsiResource(new SysMon.Metrics.PsiLine(99, 0, 0, 0), null) };
        Assert.Empty(A(s).Reasons);
    }

    [Fact]
    public void Io_avg60_alone_holds_an_active_warning_with_its_own_reason()
    {
        var a = A(Make(ioFull: 6.15, ioFull60: 20.95), ioActive: true);
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal(["IO PSI full avg60=21.0 (> 20), avg10=6.2", HealthAssessor.IoAdvice], a.Reasons);
        Assert.True(a.IoWarning);
    }

    [Fact]
    public void Io_avg60_alone_never_starts_a_warning()
    {
        var a = A(Make(ioFull: 3.2, ioFull60: 20.7));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        Assert.Empty(a.Notes);
        Assert.False(a.IoWarning);
        Assert.False(a.IoPsiWithoutDiskActivity);
    }

    [Fact]
    public void Io_avg10_starts_a_warning_whether_or_not_one_is_active()
    {
        foreach (var active in new[] { false, true })
        {
            var a = A(Make(ioFull: 22.25, ioFull60: 30), ioActive: active);
            Assert.Equal(["IO PSI full avg10=22.3 (> 20)", HealthAssessor.IoAdvice], a.Reasons);
        }
    }

    [Fact]
    public void Memory_only_warning_does_not_let_avg60_create_an_io_reason()
    {
        var m = new HealthMonitor(
            new Queue<Sample>([
                Make(availablePct: 15),
                Make(availablePct: 15, ioFull: 3, ioFull60: 20),
            ]).Dequeue, Thresholds.Default, new PeakRing(10), new ManualTimeProvider(T0));
        m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.False(m.Current.IoWarnActive);
        m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.DoesNotContain(m.Current.Raw.Reasons, r => r.StartsWith("IO PSI", StringComparison.Ordinal));
        Assert.False(m.Current.Raw.IoWarning);
    }

    [Fact]
    public void Io_avg10_wins_the_reason_when_both_are_high()
    {
        var a = A(Make(ioFull: 22.25, ioFull60: 30));
        Assert.Equal(["IO PSI full avg10=22.3 (> 20)", HealthAssessor.IoAdvice], a.Reasons);
    }

    [Theory]
    [InlineData(5, 20, HealthStatus.Ok)]
    [InlineData(20, 20, HealthStatus.Ok)]
    [InlineData(20, 20.01, HealthStatus.Warn)]
    [InlineData(0, 0, HealthStatus.Ok)]
    public void Io_avg60_boundary_is_strictly_greater(double avg10, double avg60, HealthStatus expected)
    {
        var a = A(Make(ioFull: avg10, ioFull60: avg60), ioActive: true);
        Assert.Equal(expected, a.Status);
        if (expected == HealthStatus.Ok) Assert.Empty(a.Reasons);
    }

    [Fact]
    public void Io_avg60_on_a_missing_full_line_is_ignored()
    {
        var s = Make() with { IoPressure = new SysMon.Metrics.PsiResource(new SysMon.Metrics.PsiLine(5, 99, 0, 0), null) };
        Assert.Empty(A(s).Reasons);
    }

    [Fact]
    public void Io_threshold_is_configurable()
    {
        var t = Thresholds.Default with { IoFullWarn = 2 };
        Assert.Equal(HealthStatus.Warn, A(Make(ioFull: 4.4), t).Status);
    }

    private static SysMon.Monitor.DiskBusy Disk3(double busy, double queue) => new(busy, busy, busy, queue, queue, queue);

    [Fact]
    public void Io_note_hello_world_spike_is_a_note_only()
    {
        // docker run hello-world: avg10 17.1, short queue
        var a = A(Make(ioFull: 17.05, busy: Disk3(55.95, 5.1)));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        Assert.False(a.IoWarning);
        Assert.False(a.IoPsiWithoutDiskActivity);
        Assert.Equal("IO PSI full avg10=17.1 (> 10), disk congested (busy 55.9%, queue 5.1): heavy disk IO", Assert.Single(a.Notes));
    }

    [Fact]
    public void Io_note_via_queue_alone_and_without_disk_data()
    {
        Assert.Single(A(Make(ioFull: 17, busy: Disk3(2, 1))).Notes);
        var noDisk = A(Make(ioFull: 17, busy: null));
        Assert.Equal(HealthStatus.Ok, noDisk.Status);
        Assert.Equal("IO PSI full avg10=17.0 (> 10): heavy disk IO", Assert.Single(noDisk.Notes));
    }

    [Fact]
    public void Io_note_needs_the_gate_and_is_strictly_greater()
    {
        Assert.Empty(A(Make(ioFull: 17, busy: Disk3(3, 0))).Notes);
        Assert.Empty(A(Make(ioFull: 10, busy: Disk3(97, 76))).Notes);
        Assert.Single(A(Make(ioFull: 10.01, busy: Disk3(97, 76))).Notes);
    }

    [Fact]
    public void Io_image_pull_warns_without_a_duplicate_note()
    {
        var a = A(Make(ioFull: 37, busy: Disk3(97, 76)));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal(["IO PSI full avg10=37.0 (> 20)", HealthAssessor.IoAdvice], a.Reasons);
        Assert.True(a.IoWarning);
        Assert.Empty(a.Notes);
    }

    [Fact]
    public void Io_note_zero_disables_the_note()
    {
        var t = Thresholds.Default with { IoNote = 0 };
        var a = A(Make(ioFull: 17, busy: Disk3(97, 76)), t);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Notes);
        Assert.Equal(HealthStatus.Warn, A(Make(ioFull: 37, busy: Disk3(97, 76)), t).Status);
    }

    [Fact]
    public void Io_note_at_or_above_the_warn_limit_never_shows_with_a_warning()
    {
        var t = Thresholds.Default with { IoNote = 30 };
        var a = A(Make(ioFull: 37, busy: Disk3(97, 76)), t);
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Empty(a.Notes);
        Assert.Empty(A(Make(ioFull: 25, busy: Disk3(97, 76)), t).Notes);
    }

    [Fact]
    public void Io_avg60_hold_is_dropped_once_the_disk_is_calm_now()
    {
        // avg10 15, avg60 25 after a warning, disk idle now (busy 3, queue 0): no hold, and no note either
        var a = A(Make(ioFull: 15, ioFull60: 25, busy: new SysMon.Monitor.DiskBusy(3, 3, 90, 0, 0, 5)), ioActive: true);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.False(a.IoWarning);
        Assert.Empty(a.Reasons);
        Assert.Empty(a.Notes);
    }

    [Fact]
    public void Io_avg60_hold_continues_while_the_gate_still_holds_and_keeps_io_advice()
    {
        var a = A(Make(ioFull: 12, ioFull60: 25, busy: Disk3(40, 2)), ioActive: true);
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal(["IO PSI full avg60=25.0 (> 20), avg10=12.0", HealthAssessor.IoAdvice], a.Reasons);
        Assert.True(a.IoWarning);
        // the held sample is a warning already: the note is not repeated
        Assert.Empty(a.Notes);
        // never started by the hold
        Assert.Equal(HealthStatus.Ok, A(Make(ioFull: 12, ioFull60: 25, busy: Disk3(40, 2)), ioActive: false).Status);
    }

    [Fact]
    public void Io_full_warn_10_restores_the_old_warn_threshold()
    {
        var t = Thresholds.Default with { IoFullWarn = 10 };
        var a = A(Make(ioFull: 17.05, busy: Disk3(55.95, 5.1)), t);
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal(["IO PSI full avg10=17.1 (> 10)", HealthAssessor.IoAdvice], a.Reasons);
        Assert.Empty(a.Notes);
    }

    [Fact]
    public void Io_note_does_not_hold_the_status_and_clears_with_the_next_calm_sample()
    {
        var m = new HealthMonitor(
            new Queue<Sample>([Make(ioFull: 17, busy: Disk3(55, 5)), Make(ioFull: 2, busy: Disk3(1, 0))]).Dequeue,
            Thresholds.Default, new PeakRing(10), new ManualTimeProvider(T0));
        m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.Single(m.Current.Raw.Notes);
        Assert.Empty(m.Current.HeldAdvice);
        Assert.False(m.Current.IoWarnActive);
        m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.Empty(m.Current.Raw.Notes);
    }

    [Theory]
    [InlineData(10.0, HealthStatus.Ok)]
    [InlineData(9.9, HealthStatus.Warn)]
    [InlineData(5.0, HealthStatus.Warn)]
    [InlineData(4.9, HealthStatus.Critical)]
    [InlineData(0.0, HealthStatus.Critical)]
    public void Disk_boundaries_are_strictly_less(double avail, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(disks: [Disk("/usr/local", avail)])).Status);

    [Fact]
    public void Disk_reason_texts_and_advice()
    {
        var crit = A(Make(disks: [Disk("/usr/local", 4.2)]));
        Assert.Equal(["disk /usr/local available 4.2% (< 5%)", HealthAssessor.DiskAdvice], crit.Reasons);
        var warn = A(Make(disks: [Disk("/usr/local", 7.5)]));
        Assert.Equal(["disk /usr/local available 7.5% (< 10%)", HealthAssessor.DiskAdvice], warn.Reasons);
        Assert.Equal(
            "free disk space before starting builds; ask the user before pruning images, volumes or build caches",
            HealthAssessor.DiskAdvice);
    }

    [Fact]
    public void Disk_rounding_never_contradicts_the_rule()
    {
        var a = A(Make(disks: [Disk("/d", 4.96)]));
        Assert.Equal("disk /d available 4.9% (< 5%)", a.Reasons[0]);
        var i = A(Make(disks: [Disk("/d", 50, 9.99)]));
        Assert.Equal("disk /d inodes free 9.9% (< 10%)", i.Reasons[0]);
    }

    [Theory]
    [InlineData(10.0, HealthStatus.Ok)]
    [InlineData(9.9, HealthStatus.Warn)]
    [InlineData(0.0, HealthStatus.Warn)]
    public void Inode_boundary_is_warn_only(double free, HealthStatus expected) =>
        Assert.Equal(expected, A(Make(disks: [Disk("/d", 50, free)])).Status);

    [Fact]
    public void Inode_reason_text()
    {
        var a = A(Make(disks: [Disk("/usr/local", 50, 3.1)]));
        Assert.Equal(["disk /usr/local inodes free 3.1% (< 10%)", HealthAssessor.DiskAdvice], a.Reasons);
    }

    [Fact]
    public void Invisible_disks_and_disks_with_errors_are_ignored()
    {
        var a = A(Make(disks:
        [
            Disk("/hidden", null, null, visible: false),
            Disk("/err", 1, 1, error: "EIO"),
            Disk("/ok", 60, 60),
        ]));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
    }

    [Theory]
    [InlineData(4.9, 4.99, true, HealthStatus.Critical)]
    [InlineData(4.9, 5.0, true, HealthStatus.Warn)] // 5% of a big disk are a lot of room
    [InlineData(0.1, 0.1, false, HealthStatus.Warn)] // a backup disk
    [InlineData(5.0, 0.1, true, HealthStatus.Warn)]
    public void A_low_disk_is_critical_only_with_little_room_and_where_the_work_is(double pct, double gib, bool canBeCritical, HealthStatus expected)
    {
        var disk = Disk("/d", pct) with { AvailBytes = (long)(gib * (1L << 30)), CanBeCritical = canBeCritical };
        var a = A(Make(disks: [disk]));
        Assert.Equal(expected, a.Status);
        Assert.StartsWith($"disk /d available {pct:0.0}% (< {(expected == HealthStatus.Critical ? 5 : 10)}%)", a.Reasons[0]);
        Assert.Equal(HealthAssessor.DiskAdvice, a.Reasons[1]);
    }

    [Fact]
    public void A_disk_crit_gib_of_0_leaves_only_the_percentage()
    {
        var disk = Disk("/d", 4.9) with { AvailBytes = 200L << 30 };
        Assert.Equal(HealthStatus.Critical, HealthAssessor.Assess(Make(disks: [disk]), Thresholds.Parse("disk_crit_gib=0").Value, false).Status);
        Assert.Equal(HealthStatus.Critical, HealthAssessor.Assess(Make(disks: [disk]), Thresholds.Parse("disk_crit_gib=201").Value, false).Status);
        Assert.Equal(HealthStatus.Critical, A(Make(disks: [disk with { AvailBytes = null }])).Status); // unknown: the percentage decides
    }

    [Theory]
    [InlineData("disk_warn=0,disk_crit=0", HealthStatus.Ok)]
    [InlineData("disk_warn=0", HealthStatus.Critical)]
    [InlineData("disk_crit=0", HealthStatus.Warn)]
    public void A_disk_limit_of_0_switches_that_rule_off(string spec, HealthStatus expected) =>
        Assert.Equal(expected, HealthAssessor.Assess(Make(disks: [Disk("/d", 0)]), Thresholds.Parse(spec).Value, false).Status);

    [Theory]
    [InlineData("ram_warn=0,ram_crit=0", HealthStatus.Ok)]
    [InlineData("ram_warn=0", HealthStatus.Critical)]
    [InlineData("ram_crit=0", HealthStatus.Warn)]
    public void A_ram_limit_of_0_switches_that_rule_off(string spec, HealthStatus expected) =>
        Assert.Equal(expected, HealthAssessor.Assess(Make(availablePct: 1), Thresholds.Parse(spec).Value, false).Status);

    [Fact]
    public void Without_a_ram_warning_there_is_no_fast_fall_warning_either()
    {
        var fall = new RamFall(40, 10);
        Assert.Equal(HealthStatus.Warn, HealthAssessor.Assess(Make(availablePct: 30), Thresholds.Default, false, ramSpan: fall).Status);
        Assert.Equal(HealthStatus.Ok, HealthAssessor.Assess(Make(availablePct: 30), Thresholds.Parse("ram_warn=0,ram_crit=0").Value, false, ramSpan: fall).Status);
    }

    [Fact]
    public void Hidden_disks_are_named_in_one_note()
    {
        var a = A(Make(disks: [Disk("/home", null, null, visible: false), Disk("/ok", 60, 60), Disk("/root", null, null, visible: false)]));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Equal(["disk /home, /root not checked: hidden from the service (for example by ProtectHome=yes)"], a.Notes);
        Assert.Empty(A(Make(disks: [Disk("/ok", 60, 60)])).Notes);
    }

    [Fact]
    public void Disks_that_cannot_be_read_are_named_with_the_error()
    {
        var a = A(Make(disks:
        [
            Disk("/home/a/x", null, null, error: "EACCES"),
            Disk("/home/b/y", null, null, error: "EACCES"),
            Disk("/ok", 60, 60),
            Disk("/srv", null, null, error: "EIO"),
        ]));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        Assert.Equal(
        [
            "disk /home/a/x, /home/b/y not checked: access denied (EACCES), for example by a private directory above it",
            "disk /srv not checked: statvfs failed (EIO)",
        ], a.Notes);
    }

    [Theory]
    [InlineData("/home/a/disk", 40, "/home/a/disk10, /home/a/disk11, /home/a/disk12, /home/a/disk13, /home/a/disk14, /home/a/disk15, /home/a/disk16 and 33 more")]
    [InlineData("/home/a/a-very-long-name-that-fills-the-note-already-when-it-stands-there-alone-because-it-has-more-than-120-characters-in-all/", 2,
        "/home/a/a-very-long-name-that-fills-the-note-already-when-it-stands-there-alone-because-it-has-more-than-120-characters-in-all/10 and 1 more")]
    public void Many_unchecked_disks_are_counted_so_that_the_note_stays_short(string path, int count, string named)
    {
        var a = A(Make(disks: Enumerable.Range(10, count).Select(i => Disk(path + i, null, null, visible: false)).ToList()));
        Assert.Equal([$"disk {named} not checked: hidden from the service (for example by ProtectHome=yes)"], a.Notes);
    }

    [Fact]
    public void Null_inodes_btrfs_and_null_avail_are_not_checked()
    {
        var a = A(Make(disks: [Disk("/btrfs", 50, null), Disk("/odd", null, null)]));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
    }

    [Fact]
    public void Each_disk_is_reported_and_status_is_the_max()
    {
        var a = A(Make(disks: [Disk("/a", 8), Disk("/b", 2, 5)]));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Equal(
        [
            "disk /a available 8.0% (< 10%)",
            "disk /b available 2.0% (< 5%)",
            "disk /b inodes free 5.0% (< 10%)",
            HealthAssessor.DiskAdvice,
        ], a.Reasons);
    }

    [Fact]
    public void Advice_lines_come_one_per_category_in_memory_io_disk_order()
    {
        var a = A(Make(availablePct: 15, ioFull: 25, disks: [Disk("/d", 3), Disk("/e", 50, 1)]));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Equal(
        [
            "RAM available 15.0% (< 20%)",
            "IO PSI full avg10=25.0 (> 20)",
            "disk /d available 3.0% (< 5%)",
            "disk /e inodes free 1.0% (< 10%)",
            HealthAssessor.Advice,
            HealthAssessor.IoAdvice,
            HealthAssessor.DiskAdvice,
        ], a.Reasons);
    }

    [Fact]
    public void Only_the_raised_categories_get_advice()
    {
        var io = A(Make(ioFull: 25));
        Assert.DoesNotContain(HealthAssessor.Advice, io.Reasons);
        Assert.DoesNotContain(HealthAssessor.DiskAdvice, io.Reasons);
        var mem = A(Make(availablePct: 15, ioFull: 1, disks: [Disk("/d", 90)]));
        Assert.Equal([ "RAM available 15.0% (< 20%)", HealthAssessor.Advice], mem.Reasons);
    }

    [Fact]
    public void Missing_meminfo_alone_earns_no_memory_advice_but_io_still_does()
    {
        var a = A(Make(memory: false, ioFull: 30));
        Assert.Equal(["meminfo unavailable", "IO PSI full avg10=30.0 (> 20)", HealthAssessor.IoAdvice], a.Reasons);
    }

    [Theory]
    [InlineData(49.9, false)]
    [InlineData(50.0, true)]
    [InlineData(84.0, true)]
    public void Cpu_note_at_avg10_never_changes_the_status(double avg10, bool noted)
    {
        var a = A(Make(cpuSome10: avg10, cpuSome60: 10));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        if (noted)
            Assert.Equal([$"CPU PSI some avg10={avg10:0.0} (>= 50): runnable tasks are waiting for CPU"], a.Notes);
        else
            Assert.Empty(a.Notes);
    }

    [Theory]
    [InlineData(49.9, HealthStatus.Ok)]
    [InlineData(50.0, HealthStatus.Warn)]
    [InlineData(72.3, HealthStatus.Warn)]
    public void Cpu_warn_at_avg60(double avg60, HealthStatus expected)
    {
        var a = A(Make(cpuSome10: 0, cpuSome60: avg60), CpuWarnOn);
        Assert.Equal(expected, a.Status);
        Assert.Equal(expected == HealthStatus.Warn, a.CpuWarning);
        if (expected == HealthStatus.Warn)
            Assert.Equal([$"CPU PSI some avg60={avg60:0.0} (>= 50)", HealthAssessor.CpuAdvice], a.Reasons);
        else
            Assert.Empty(a.Reasons);
    }

    [Fact]
    public void Cpu_avg10_burst_with_calm_avg60_is_only_a_note()
    {
        var a = A(Make(cpuSome10: 95, cpuSome60: 20), CpuWarnOn);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Single(a.Notes);
        Assert.False(a.CpuWarning);
    }

    [Fact]
    public void Cpu_is_never_critical_even_at_100_percent()
    {
        var a = A(Make(cpuSome10: 100, cpuSome60: 100, cpuFull10: 100), CpuWarnOn);
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal(["CPU PSI some avg60=100.0 (>= 50)", HealthAssessor.CpuAdvice], a.Reasons);
        Assert.Equal("reduce parallel CPU-heavy work (make -j, test workers, parallel builds)", HealthAssessor.CpuAdvice);
    }

    [Fact]
    public void Cpu_warning_is_off_by_default_so_full_load_only_adds_the_note()
    {
        var a = A(Make(cpuSome10: 100, cpuSome60: 100, cpuFull10: 100));
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        Assert.False(a.CpuWarning);
        Assert.Equal(["CPU PSI some avg10=100.0 (>= 50): runnable tasks are waiting for CPU"], a.Notes);
    }

    [Fact]
    public void Cpu_rule_ignores_the_full_line()
    {
        var withFull = A(Make(cpuSome10: 0, cpuSome60: 0, cpuFull10: 100), CpuWarnOn);
        Assert.Equal(HealthStatus.Ok, withFull.Status);
        Assert.Empty(withFull.Notes);
    }

    [Fact]
    public void Cpu_limits_of_zero_disable_the_rules_and_missing_data_is_ignored()
    {
        var off = Thresholds.Default with { CpuNote = 0, CpuWarn = 0 };
        var a = A(Make(cpuSome10: 100, cpuSome60: 100), off);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Notes);
        Assert.Equal(HealthStatus.Ok, A(Make()).Status);
    }

    [Fact]
    public void Cpu_custom_limits_apply()
    {
        var t = Thresholds.Default with { CpuNote = 30, CpuWarn = 40 };
        var a = A(Make(cpuSome10: 35, cpuSome60: 41), t);
        Assert.Equal(["CPU PSI some avg60=41.0 (>= 40)", HealthAssessor.CpuAdvice], a.Reasons);
        Assert.Equal(["CPU PSI some avg10=35.0 (>= 30): runnable tasks are waiting for CPU"], a.Notes);
    }

    [Fact]
    public void Cpu_warn_with_memory_warn_orders_reasons_and_advice_canonically()
    {
        var a = A(Make(availablePct: 15, cpuSome10: 0, cpuSome60: 60, disks: [Disk("/d", 8)]), CpuWarnOn);
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal(
        [
            "RAM available 15.0% (< 20%)",
            "disk /d available 8.0% (< 10%)",
            "CPU PSI some avg60=60.0 (>= 50)",
            HealthAssessor.Advice,
            HealthAssessor.DiskAdvice,
            HealthAssessor.CpuAdvice,
        ], a.Reasons);
    }

    [Fact]
    public void Cpu_does_not_soften_a_critical_status()
    {
        var a = A(Make(availablePct: 5, cpuSome10: 90, cpuSome60: 90), CpuWarnOn);
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Contains(HealthAssessor.CpuAdvice, a.Reasons);
    }
}
