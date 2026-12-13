using SysMon.Events;
using SysMon.Metrics;
using SysMon.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class RamDropTests
{
    private readonly ManualTimeProvider _time = new(T0);

    /// <summary>A monitor that reads (ram %, io full avg10) from a script, one entry per tick, advancing the clock by the interval.</summary>
    private sealed class Rig
    {
        public readonly HealthMonitor Monitor;
        public readonly List<HealthChange> Changes = [];
        private readonly ManualTimeProvider _time;
        private readonly TimeSpan _interval;
        private (double Ram, double? Swap, double? Io) _next;

        public Rig(ManualTimeProvider time, Thresholds? t = null, TimeSpan? interval = null)
        {
            _time = time;
            _interval = interval ?? TimeSpan.FromSeconds(1);
            Monitor = new HealthMonitor(() => Make(availablePct: _next.Ram, swapFreePct: _next.Swap ?? 100, ioFull: _next.Io, ioFull60: _next.Io ?? 0, at: time.GetUtcNow()),
                t ?? Thresholds.Default, new PeakRing(1000), time);
            Monitor.Changed += Changes.Add;
        }

        public HealthSnapshot Step(double ram, double? swap = null, double? io = null)
        {
            _next = (ram, swap, io);
            Monitor.Tick();
            var s = Monitor.Current!;
            _time.Advance(_interval);
            return s;
        }
    }

    private Rig NewRig(Thresholds? t = null, TimeSpan? interval = null) => new(_time, t, interval);

    // ---- the live ramp: 87% -> 20% over 29 s, 1 s samples
    private static double Ramp(int sec) => 87 - 67.0 * sec / 29;

    [Fact]
    public void The_live_ramp_warns_early_and_well_above_the_ram_warn_threshold()
    {
        var rig = NewRig();
        int? firstWarn = null;
        for (var s = 0; s <= 29; s++)
        {
            var snap = rig.Step(Ramp(s));
            if (snap.Effective == HealthStatus.Warn && firstWarn is null) firstWarn = s;
        }
        Assert.NotNull(firstWarn);
        Assert.InRange(firstWarn.Value, 5, 8);                // a few seconds into the fall, not 10 s after it
        Assert.True(Ramp(firstWarn.Value) > 60);              // far above the 20% threshold
        var change = rig.Changes[0];
        Assert.Equal((HealthStatus.Ok, HealthStatus.Warn), (change.From, change.To));
        Assert.Contains(change.Snapshot.Raw.Reasons, r => r.Contains("falling 2.3 pp/s") && r.Contains("reaches 20% in ~"));
        Assert.Equal([HealthAssessor.RamDropAdvice], change.Snapshot.HeldAdvice);
    }

    [Fact]
    public void The_reason_has_the_documented_shape()
    {
        var rig = NewRig();
        // 87% held, then falling 2.3 pp/s: after 10 s at 64%... use the exact figures of the live case
        for (var s = 0; s < 10; s++) rig.Step(87);
        HealthSnapshot? snap = null;
        for (var s = 1; s <= 10; s++) snap = rig.Step(87 - 2.3 * s);
        // The history holds 10 s of 87%/64.x%: the rule fired already while falling; check the text at the end of the fall.
        Assert.Contains(snap!.Raw.Reasons, r =>
            r.StartsWith("RAM available 6", StringComparison.Ordinal) && r.Contains("falling 2.3 pp/s (−23 pp in 10 s), reaches 20% in ~"));
    }

    [Fact]
    public void An_io_warn_clearing_in_the_middle_of_a_fast_fall_does_not_give_ok()
    {
        var rig = NewRig();
        HealthSnapshot snap = null!;
        // 12 s of IO warn (psi above io_full_warn, no disk data so the PSI alone decides) while RAM falls from 87%.
        for (var s = 0; s < 12; s++) snap = rig.Step(Ramp(s), io: 30);
        Assert.Equal(HealthStatus.Warn, snap.Effective);
        // IO calms down; RAM keeps falling for the next 12 s.
        for (var s = 12; s < 24; s++)
        {
            snap = rig.Step(Ramp(s), io: 0);
            Assert.Equal(HealthStatus.Warn, snap.Effective);
            Assert.True(snap.Raw.Reasons.Any(r => r.Contains("falling")), $"second {s}");
        }
        Assert.Single(rig.Changes);                 // never went back to ok
    }

    [Fact]
    public void A_build_like_rise_in_usage_does_not_warn()
    {
        var rig = NewRig();
        for (var s = 0; s <= 20; s++) Assert.Equal(HealthStatus.Ok, rig.Step(90 - 12.0 * s / 20).Effective);
        for (var s = 0; s < 30; s++) Assert.Equal(HealthStatus.Ok, rig.Step(78).Effective);
        Assert.Empty(rig.Changes);
    }

    [Fact]
    public void Too_little_history_keeps_the_rule_silent()
    {
        var rig = NewRig();
        rig.Step(90);
        rig.Step(30);       // 60 pp in one second: still just two samples
        Assert.Equal(HealthStatus.Ok, rig.Monitor.Current!.Effective);
        rig.Step(30);
        rig.Step(30);
        Assert.Equal(HealthStatus.Ok, rig.Monitor.Current!.Effective);
    }

    [Fact]
    public void Drop_threshold_edge_is_inclusive_and_the_horizon_gate_applies()
    {
        // 10 s window: exactly 15 pp over 10 s = 1.5 pp/s; from 50% that reaches 20% in 20 s (<= 30): warns.
        var rig = NewRig();
        for (var s = 0; s < 10; s++) rig.Step(65);
        var snap = rig.Step(50);   // the sample 10 s ago was 65
        Assert.Equal(HealthStatus.Warn, snap.Effective);

        // 14.9 pp: below the drop threshold
        var rig2 = NewRig();
        for (var s = 0; s < 10; s++) rig2.Step(64.9);
        Assert.Equal(HealthStatus.Ok, rig2.Step(50).Effective);

        // 1.5 pp/s but far from the limit: at 80% it would take 40 s to reach 20% (> 30 s): no warning
        var rig3 = NewRig();
        for (var s = 0; s < 10; s++) rig3.Step(95);
        Assert.Equal(HealthStatus.Ok, rig3.Step(80).Effective);
        // the same fall from 65% -> 50% is accepted above; 20 pp/10 s from 95 -> 75 reaches 20 in 27.5 s
        var rig4 = NewRig();
        for (var s = 0; s < 10; s++) rig4.Step(95);
        Assert.Equal(HealthStatus.Warn, rig4.Step(75).Effective);
    }

    [Fact]
    public void Ram_drop_pp_zero_disables_the_rule()
    {
        var rig = NewRig(Thresholds.Default with { RamDropPp = 0 });
        for (var s = 0; s <= 25; s++) Assert.Equal(HealthStatus.Ok, rig.Step(Ramp(s)).Effective);
    }

    [Fact]
    public void The_rule_works_with_a_five_second_interval()
    {
        var rig = NewRig(interval: TimeSpan.FromSeconds(5));
        // 87 -> 61 -> 35 over 10 s: 2.6 pp/s
        rig.Step(87);
        rig.Step(87);
        rig.Step(87);
        var a = rig.Step(74);
        Assert.Equal(HealthStatus.Ok, a.Effective);           // 13 pp in 10 s: below 15
        var b = rig.Step(55);                                 // 32 pp in 10 s (3.2 pp/s), reaches 20 in ~11 s
        Assert.Equal(HealthStatus.Warn, b.Effective);
        Assert.Contains(b.Raw.Reasons, r => r.Contains("falling 3.2 pp/s") && r.Contains("(−32 pp in 10 s)"));
    }

    [Fact]
    public void The_rule_never_raises_critical_and_is_replaced_by_the_normal_rule_below_ram_warn()
    {
        var rig = NewRig();
        for (var s = 0; s < 10; s++) rig.Step(60);
        var snap = rig.Step(12);   // 48 pp in 10 s and already below ram_warn
        Assert.Equal(HealthStatus.Warn, snap.Raw.Status);
        Assert.Contains(snap.Raw.Reasons, r => r == "RAM available 12.0% (< 20%)");
        Assert.DoesNotContain(snap.Raw.Reasons, r => r.Contains("falling"));
        Assert.Contains(HealthAssessor.Advice, snap.Raw.Reasons);
        Assert.DoesNotContain(HealthAssessor.RamDropAdvice, snap.Raw.Reasons);
    }

    [Fact]
    public void Assess_is_silent_without_a_span_and_fires_with_one()
    {
        var s = Make(availablePct: 41.7);
        Assert.Equal(HealthStatus.Ok, HealthAssessor.Assess(s, Thresholds.Default).Status);
        var a = HealthAssessor.Assess(s, Thresholds.Default, ramSpan: new RamFall(23, 10));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal(
            ["RAM available 41.7% falling 2.3 pp/s (−23 pp in 10 s), reaches 20% in ~10 s", HealthAssessor.RamDropAdvice],
            a.Reasons);
    }

    [Fact]
    public void Held_warn_from_the_drop_rule_gets_the_ram_drop_advice_in_memory_position()
    {
        var fresh = HealthAssessor.Assess(Make(availablePct: 50), Thresholds.Default);
        var held = new[] { HealthAssessor.RamDropAdvice };
        var reasons = HealthReasons.Combine(HealthStatus.Warn, fresh, HealthStatus.Warn, held);
        Assert.Contains(HealthAssessor.RamDropAdvice, reasons);
        Assert.DoesNotContain(HealthAssessor.IoAdvice, reasons);
        // order: memory, RAM drop, IO
        var both = HealthReasons.Combine(HealthStatus.Warn, fresh, HealthStatus.Warn, [HealthAssessor.IoAdvice, HealthAssessor.RamDropAdvice, HealthAssessor.Advice]);
        Assert.Equal([HealthAssessor.Advice, HealthAssessor.RamDropAdvice, HealthAssessor.IoAdvice], both.Where(HealthAssessor.IsAdvice));
    }

    [Fact]
    public void A_status_change_event_carries_the_drop_reason()
    {
        var store = new EventStore(null, _time);
        var reader = new MetricsReader(new ProcFs(Path.GetTempPath() + "/sysmon-nonexistent-" + Guid.NewGuid().ToString("N")));
        var recorder = new EventRecorder(store, reader, () => null, null, new KillIdentifier(reader, _time), _time);
        var rig = NewRig();
        rig.Monitor.Changed += recorder.OnStatusChange;
        for (var s = 0; s <= 12; s++) rig.Step(Ramp(s));
        var e = Assert.Single(store.Query(TimeSpan.FromHours(1), null, 10));
        Assert.Equal(("ok", "warn"), (e.From, e.To));
        Assert.Contains(e.Reasons!, r => r.Contains("falling") && r.Contains("pp/s"));
        Assert.Contains(HealthAssessor.RamDropAdvice, e.Reasons!);
    }

    [Fact]
    public void Peaks_report_the_largest_drop_over_the_window()
    {
        var rig = NewRig();
        for (var s = 0; s < 10; s++) rig.Step(90);
        Assert.Equal(0, rig.Monitor.Peaks.Summarize(TimeSpan.FromMinutes(5), _time.GetUtcNow()).MaxRamDropPp);
        for (var s = 1; s <= 10; s++) rig.Step(90 - 2.5 * s);
        for (var s = 0; s < 10; s++) rig.Step(65);
        var peak = rig.Monitor.Peaks.Summarize(TimeSpan.FromMinutes(5), _time.GetUtcNow());
        Assert.Equal(25, peak.MaxRamDropPp!.Value, 3);
    }

    [Fact]
    public void Peaks_have_no_drop_without_history()
    {
        var rig = NewRig();
        rig.Step(90);
        Assert.Null(rig.Monitor.Peaks.Summarize(TimeSpan.FromMinutes(5), _time.GetUtcNow()).MaxRamDropPp);
    }

    // ---- band
    [Fact]
    public void Flapping_around_ram_warn_stays_warn_with_the_band()
    {
        var rig = NewRig(Thresholds.Default with { RamDropPp = 0 });
        Assert.Equal(HealthStatus.Warn, rig.Step(19.9).Effective);
        var s = rig.Step(21.0);
        Assert.Equal(HealthStatus.Warn, s.Effective);
        Assert.Equal(HealthStatus.Ok, s.Raw.Status);                       // the honest raw status
        Assert.Contains(s.Raw.Notes, n => n.Contains("within 2 pp of ram_warn"));
        s = rig.Step(19.8);
        Assert.Equal(HealthStatus.Warn, s.Effective);
        Assert.Single(rig.Changes);                                       // one transition, no second warn event
    }

    [Fact]
    public void Recovery_to_threshold_plus_band_clears_after_five_calm_samples()
    {
        var rig = NewRig(Thresholds.Default with { RamDropPp = 0 });
        rig.Step(19.9);
        for (var i = 0; i < 20; i++) Assert.Equal(HealthStatus.Warn, rig.Step(21.9).Effective);   // inside the band: never calm
        for (var i = 0; i < 4; i++) Assert.Equal(HealthStatus.Warn, rig.Step(22).Effective);
        Assert.Equal(HealthStatus.Ok, rig.Step(22).Effective);
    }

    [Fact]
    public void Band_zero_restores_the_old_behaviour()
    {
        var rig = NewRig(Thresholds.Default with { RamDropPp = 0, RamBand = 0 });
        rig.Step(19.9);
        for (var i = 0; i < 4; i++) Assert.Equal(HealthStatus.Warn, rig.Step(21.0).Effective);
        Assert.Equal(HealthStatus.Ok, rig.Step(21.0).Effective);
    }

    [Fact]
    public void The_band_does_not_start_a_warning()
    {
        var rig = NewRig(Thresholds.Default with { RamDropPp = 0 });
        for (var i = 0; i < 10; i++) Assert.Equal(HealthStatus.Ok, rig.Step(21).Effective);
    }

    [Fact]
    public void The_critical_level_has_its_own_band()
    {
        var rig = NewRig(Thresholds.Default with { RamDropPp = 0 });
        Assert.Equal(HealthStatus.Critical, rig.Step(9).Effective);
        // 11% is above ram_crit but inside its band: not calmer than critical
        for (var i = 0; i < 10; i++) Assert.Equal(HealthStatus.Critical, rig.Step(11).Effective);
        // 13% is calmer (warn level); after 5 such samples the status falls to warn, not to ok
        for (var i = 0; i < 4; i++) Assert.Equal(HealthStatus.Critical, rig.Step(13).Effective);
        Assert.Equal(HealthStatus.Warn, rig.Step(13).Effective);
        // and warn keeps its own band
        for (var i = 0; i < 10; i++) Assert.Equal(HealthStatus.Warn, rig.Step(21).Effective);
    }

    [Fact]
    public void The_swap_band_works_like_the_ram_band_with_swap_band_zero_as_off()
    {
        var rig = NewRig();
        Assert.Equal(HealthStatus.Warn, rig.Step(60, swap: 14).Effective);
        for (var i = 0; i < 10; i++) Assert.Equal(HealthStatus.Warn, rig.Step(60, swap: 16).Effective);
        for (var i = 0; i < 4; i++) Assert.Equal(HealthStatus.Warn, rig.Step(60, swap: 17).Effective);
        Assert.Equal(HealthStatus.Ok, rig.Step(60, swap: 17).Effective);

        var off = new Rig(_time, Thresholds.Default with { SwapBand = 0 });
        off.Step(60, swap: 14);
        for (var i = 0; i < 4; i++) off.Step(60, swap: 16);
        Assert.Equal(HealthStatus.Ok, off.Step(60, swap: 16).Effective);
    }

    [Fact]
    public void Held_status_in_the_band_keeps_the_memory_advice_and_a_recovering_line()
    {
        var rig = NewRig(Thresholds.Default with { RamDropPp = 0 });
        rig.Step(19.9);
        var snap = rig.Step(21);
        var reasons = HealthReasons.Combine(snap.Effective, snap.Raw, snap.Effective, snap.HeldAdvice);
        Assert.Contains(reasons, r => r.StartsWith("recovering: status held at warn", StringComparison.Ordinal));
        Assert.Contains(HealthAssessor.Advice, reasons);
    }

    // ---- RamTrend
    [Fact]
    public void Ram_trend_uses_timestamps_and_prunes_old_samples()
    {
        var trend = new RamTrend(TimeSpan.FromSeconds(10));
        Assert.Null(trend.Span(T0, 50));
        trend.Add(T0, 80);
        Assert.Null(trend.Span(T0.AddSeconds(4), 50));                 // younger than half the window
        var span = trend.Span(T0.AddSeconds(5), 60)!.Value;
        Assert.Equal((20, 5), (span.DropPp, span.Seconds));
        trend.Add(T0.AddSeconds(5), 60);
        trend.Add(T0.AddSeconds(15), 40);
        span = trend.Span(T0.AddSeconds(15.2), 40)!.Value;             // T0 is 15.2 s old: gone; the sample at 5 s is the reference
        Assert.Equal(20, span.DropPp, 6);
        Assert.Equal(10.2, span.Seconds, 6);
        Assert.Equal(0, trend.Span(T0.AddSeconds(20), 70)!.Value.DropPp);   // a rise is no drop
        trend.Add(T0.AddSeconds(1), 10);                                // the clock stepped back: start over
        Assert.Null(trend.Span(T0.AddSeconds(2), 5));
    }

    // ---- thresholds
    [Fact]
    public void Defaults_and_parsing_of_the_new_keys()
    {
        var d = Thresholds.Default;
        Assert.Equal((15, 10, 30, 2, 2), (d.RamDropPp, d.RamDropWindowS, d.RamDropHorizonS, d.RamBand, d.SwapBand));
        var (v, errors) = Thresholds.Parse("ram_drop_pp=20,ram_drop_window_s=5,ram_drop_horizon_s=60,ram_band=3.5,swap_band=0");
        Assert.Empty(errors);
        Assert.Equal((20, 5, 60, 3.5, 0), (v.RamDropPp, v.RamDropWindowS, v.RamDropHorizonS, v.RamBand, v.SwapBand));
        Assert.Equal(0, Thresholds.Parse("ram_drop_pp=0").Value.RamDropPp);
    }

    [Theory]
    [InlineData("ram_drop_pp=101")]
    [InlineData("ram_drop_pp=-1")]
    [InlineData("ram_drop_window_s=0")]
    [InlineData("ram_drop_window_s=301")]
    [InlineData("ram_drop_horizon_s=0")]
    [InlineData("ram_drop_horizon_s=3601")]
    [InlineData("ram_band=-1")]
    [InlineData("ram_band=51")]
    [InlineData("swap_band=abc")]
    [InlineData("ram_drop_pp=")]
    public void Bad_new_values_keep_the_default_and_report(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(Thresholds.Default, v);
    }
}
