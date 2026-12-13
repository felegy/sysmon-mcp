using System.Text.Json;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Payloads;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class PsiFastTests
{
    private readonly ManualTimeProvider _time = new(T0);

    private static PsiResource Psi(double some, double full, long someTotal, long fullTotal) =>
        new(new PsiLine(some, 0, 0, someTotal), new PsiLine(full, 0, 0, fullTotal));

    /// <summary>Runs a monitor over a per-second script and returns the effective status after each tick.</summary>
    private List<HealthSnapshot> Run(int seconds, Func<int, Sample> script, Thresholds? t = null)
    {
        var start = _time.GetUtcNow();
        var monitor = new HealthMonitor(() => script((int)(_time.GetUtcNow() - start).TotalSeconds), t ?? Thresholds.Default,
            new PeakRing(1000), _time);
        var result = new List<HealthSnapshot>();
        for (var s = 0; s < seconds; s++)
        {
            monitor.Tick();
            result.Add(monitor.Current!);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        return result;
    }

    // The kill: full stalls 40% of the time until second 10, then stops. avg10 decays 40 -> 10 over 15 s, RAM is back at 95%.
    private Sample Kill(int s) => Make(availablePct: 95, at: _time.GetUtcNow(),
        some: Math.Max(10, 45 - 2.0 * Math.Max(0, s - 10)), full: Math.Max(10, 40 - 2.0 * Math.Max(0, s - 10)),
        someTotalUs: 450_000L * Math.Min(s, 10), fullTotalUs: 400_000L * Math.Min(s, 10));

    private static int FirstOk(List<HealthSnapshot> run, int from) =>
        run.FindIndex(from, r => r.Effective == HealthStatus.Ok);

    [Fact]
    public void After_a_kill_the_status_recovers_in_about_five_to_seven_samples_instead_of_twenty()
    {
        var fast = Run(40, Kill);
        Assert.Equal(HealthStatus.Critical, fast[9].Effective);
        var fastOk = FirstOk(fast, 10);
        Assert.InRange(fastOk - 10, 5, 8);

        var old = Run(40, Kill, Thresholds.Default with { PsiFastWindowS = 0 });
        var oldOk = FirstOk(old, 10);
        Assert.True(oldOk - 10 >= 18, $"old behaviour recovered after {oldOk - 10} s");
        Assert.True(oldOk - fastOk >= 10);
    }

    [Fact]
    public void The_note_says_why_the_status_is_recovering()
    {
        var run = Run(16, Kill);
        var note = Assert.Single(run[13].Raw.Notes, n => n.StartsWith("memory PSI full", StringComparison.Ordinal));
        Assert.Equal("memory PSI full avg10=34.0 is still decaying, but the stall rate over the last 2 s is 0.0% (< 10): not counted", note);
        Assert.DoesNotContain(run[13].Raw.Reasons, r => r.StartsWith("memory PSI", StringComparison.Ordinal));
        Assert.Equal(HealthStatus.Ok, run[13].Raw.Status);
        // Still critical for the hysteresis: the usual calm samples apply.
        Assert.Equal(HealthStatus.Critical, run[13].Effective);
    }

    [Fact]
    public void Sustained_pressure_at_the_threshold_rate_stays_critical()
    {
        // 12% stall rate, above psi_full_crit (10) and psi_some_warn (20 needs 20+).
        var run = Run(40, s => Make(availablePct: 95, at: _time.GetUtcNow(), some: 25, full: 18,
            someTotalUs: 250_000L * s, fullTotalUs: 120_000L * s));
        Assert.All(run.Skip(3), r => Assert.Equal(HealthStatus.Critical, r.Effective));
        Assert.DoesNotContain(run[30].Raw.Notes, n => n.Contains("still decaying", StringComparison.Ordinal));
    }

    [Fact]
    public void A_full_line_that_stopped_still_lets_a_running_some_line_warn()
    {
        // full total flat, some still stalls 30% of the time with avg10 25 > psi_some_warn.
        var run = Run(20, s => Make(availablePct: 95, at: _time.GetUtcNow(), some: 25, full: 18,
            someTotalUs: 300_000L * s, fullTotalUs: 0));
        Assert.Equal(HealthStatus.Warn, run[10].Raw.Status);
        Assert.Contains(run[10].Raw.Reasons, r => r.StartsWith("memory PSI some avg10=25.0", StringComparison.Ordinal));
        Assert.Contains(run[10].Raw.Notes, n => n.StartsWith("memory PSI full avg10=18.0 is still decaying", StringComparison.Ordinal));
    }

    [Fact]
    public void A_short_spike_with_low_averages_never_raises()
    {
        var run = Run(20, s => Make(availablePct: 95, at: _time.GetUtcNow(), some: 2, full: 1,
            someTotalUs: s >= 10 ? 1_000_000L * s : 0, fullTotalUs: s >= 10 ? 1_000_000L * s : 0));
        Assert.All(run, r => Assert.Equal(HealthStatus.Ok, r.Effective));
        Assert.All(run, r => Assert.Empty(r.Raw.Notes));
    }

    [Fact]
    public void A_counter_reset_makes_the_rate_silent_and_the_old_rule_applies()
    {
        // The counter jumps back to a small value at second 8 while avg10 stays high; no rate, so avg10 decides.
        var run = Run(14, s => Make(availablePct: 95, at: _time.GetUtcNow(), some: 45, full: 40,
            someTotalUs: s < 8 ? 1_000_000_000 + 450_000L * s : 5, fullTotalUs: s < 8 ? 1_000_000_000 + 400_000L * s : 5));
        Assert.Equal(HealthStatus.Critical, run[9].Raw.Status);
        Assert.Contains(run[9].Raw.Reasons, r => r.StartsWith("memory PSI full avg10=40.0", StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_totals_or_lines_leave_the_old_behaviour()
    {
        var trend = new PsiTrend(TimeSpan.FromSeconds(2));
        var one = new PsiResource(null, new PsiLine(40, 0, 0, 100));
        trend.Add(T0, one);
        trend.Add(T0.AddSeconds(1), one);
        trend.Add(T0.AddSeconds(2), one);
        var rates = trend.Rates(T0.AddSeconds(2), one);
        Assert.NotNull(rates);
        Assert.Null(rates.Value.Some);
        Assert.Equal(0, rates.Value.Full);
        Assert.Null(trend.Rates(T0.AddSeconds(2), null));

        var a = HealthAssessor.Assess(Make(availablePct: 95, some: 5, full: 40), Thresholds.Default, psiRates: new PsiRates(null, null, 2));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Empty(a.Notes);
        Assert.Equal(HealthStatus.Critical, HealthAssessor.Assess(Make(availablePct: 95, full: 40), Thresholds.Default).Status);
    }

    [Fact]
    public void A_window_of_zero_is_the_old_behaviour_and_remembers_nothing()
    {
        var trend = new PsiTrend(TimeSpan.Zero);
        trend.Add(T0, Psi(1, 1, 1, 1));
        Assert.Null(trend.Rates(T0.AddSeconds(2), Psi(1, 1, 1, 1)));
        var a = HealthAssessor.Assess(Make(availablePct: 95, full: 40), Thresholds.Default with { PsiFastWindowS = 0 },
            psiRates: new PsiRates(0, 0, 2));
        // Even a rate that is handed in is ignored by the monitor path, but the assessor itself only trusts what it is given.
        Assert.Equal(HealthStatus.Ok, a.Status);
        var run = Run(20, Kill, Thresholds.Default with { PsiFastWindowS = 0 });
        Assert.Equal(HealthStatus.Critical, run[15].Effective);
        Assert.Empty(run[15].Raw.Notes);
    }

    [Fact]
    public void Ram_below_the_threshold_keeps_critical_whatever_the_stall_rate()
    {
        var run = Run(20, s => Make(availablePct: 5, at: _time.GetUtcNow(), some: 45, full: 40, someTotalUs: 0, fullTotalUs: 0));
        Assert.All(run, r => Assert.Equal(HealthStatus.Critical, r.Effective));
        Assert.Contains(run[10].Raw.Reasons, r => r.StartsWith("RAM available 5.0%", StringComparison.Ordinal));
        Assert.DoesNotContain(run[10].Raw.Reasons, r => r.StartsWith("memory PSI", StringComparison.Ordinal));
        Assert.Contains(run[10].Raw.Notes, n => n.Contains("still decaying", StringComparison.Ordinal));
    }

    [Fact]
    public void The_rate_needs_enough_history_and_survives_a_clock_step()
    {
        var trend = new PsiTrend(TimeSpan.FromSeconds(2));
        trend.Add(T0, Psi(0, 0, 0, 0));
        Assert.Null(trend.Rates(T0.AddSeconds(0.5), Psi(0, 0, 100, 100)));    // younger than half the window
        var r = trend.Rates(T0.AddSeconds(2), Psi(0, 0, 400_000, 200_000))!.Value;
        Assert.Equal(20, r.Some!.Value, 6);
        Assert.Equal(10, r.Full!.Value, 6);
        Assert.Equal(2, r.Seconds, 6);
        trend.Add(T0.AddSeconds(5), Psi(0, 0, 0, 0));
        trend.Add(T0.AddSeconds(1), Psi(0, 0, 0, 0));                         // clock stepped back: start over
        Assert.Null(trend.Rates(T0.AddSeconds(1.2), Psi(0, 0, 9, 9)));
        trend.Add(T0.AddSeconds(100), Psi(0, 0, 0, 0));
        Assert.Null(trend.Rates(T0.AddSeconds(100.4), Psi(0, 0, 9, 9)));
    }

    // ---- the health tool's fresh sample agrees with the monitor

    private sealed class ProcRoot : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "sysmon-psi-" + Guid.NewGuid().ToString("N"));

        public ProcRoot()
        {
            Directory.CreateDirectory(Path.Combine(Dir, "proc", "pressure"));
            File.Copy(Path.Combine(Fixture.Dir, "root", "proc", "meminfo"), Path.Combine(Dir, "proc", "meminfo"));
        }

        public void Pressure(double avg, long someTotal, long fullTotal) =>
            File.WriteAllText(Path.Combine(Dir, "proc", "pressure", "memory"),
                FormattableString.Invariant($"some avg10={avg + 5:0.00} avg60=10.00 avg300=5.00 total={someTotal}\n")
                + FormattableString.Invariant($"full avg10={avg:0.00} avg60=10.00 avg300=5.00 total={fullTotal}\n"));

        public void Dispose() => Directory.Delete(Dir, recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_health_tool_and_the_monitor_agree(bool stillStalling)
    {
        using var root = new ProcRoot();
        var reader = new MetricsReader(new ProcFs(root.Dir), new Metrics.FakeFsStats(_ => new FsStat(4096, 1000, 250, 5000, 4000)), null);
        var sampler = new Sampler(reader, _time, sleep: _ => { });
        var monitor = new HealthMonitor(sampler.Take, Thresholds.Default, new PeakRing(100), _time);
        var health = new HealthService(sampler, Thresholds.Default, monitor);

        // 12 s of stalling (40% full), then the totals stop (or keep growing) while avg10 is still 30.
        for (var s = 0; s < 14; s++)
        {
            var growing = s < 12 || stillStalling;
            root.Pressure(s < 12 ? 40 : 30, 450_000L * (growing ? s : 11), 400_000L * (growing ? s : 11));
            monitor.Tick();
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        root.Pressure(30, 450_000L * (stillStalling ? 14 : 11), 400_000L * (stillStalling ? 14 : 11));
        var report = health.Check();
        var expected = stillStalling ? HealthStatus.Critical : HealthStatus.Ok;
        Assert.Equal(expected, monitor.Current!.Raw.Status);
        Assert.Equal(expected, report.FreshStatus);
        Assert.Equal(stillStalling, report.Reasons.Any(r => r.StartsWith("memory PSI full", StringComparison.Ordinal)));
        Assert.Equal(!stillStalling, report.Notes!.Any(n => n.Contains("still decaying", StringComparison.Ordinal)));
        // The monitor still holds critical (calm samples), so the report's status is the held one.
        Assert.Equal(HealthStatus.Critical, report.Status);

        using var d = JsonDocument.Parse(JsonOut.Write(w => HealthPayload.Write(w, report)));
        Assert.Equal(stillStalling ? 40.0 : 0.0, d.RootElement.GetProperty("psi_memory_full_rate_pct").GetDouble(), 1);
        Assert.Equal(stillStalling ? 45.0 : 0.0, d.RootElement.GetProperty("psi_memory_some_rate_pct").GetDouble(), 1);
    }

    [Fact]
    public void Without_a_monitor_the_rate_fields_are_null_and_avg10_decides()
    {
        using var root = new ProcRoot();
        root.Pressure(30, 1, 1);
        var reader = new MetricsReader(new ProcFs(root.Dir), new Metrics.FakeFsStats(_ => new FsStat(4096, 1000, 250, 5000, 4000)), null);
        var health = new HealthService(new Sampler(reader, _time, sleep: _ => { }), Thresholds.Default, monitor: null);
        var report = health.Check();
        Assert.Equal(HealthStatus.Critical, report.Status);
        using var d = JsonDocument.Parse(JsonOut.Write(w => HealthPayload.Write(w, report)));
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("psi_memory_full_rate_pct").ValueKind);
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("psi_memory_some_rate_pct").ValueKind);
    }

    // ---- thresholds

    [Fact]
    public void Default_and_parsing_of_psi_fast_window_s()
    {
        Assert.Equal(2, Thresholds.Default.PsiFastWindowS);
        var (v, errors) = Thresholds.Parse("psi_fast_window_s=5");
        Assert.Empty(errors);
        Assert.Equal(5, v.PsiFastWindowS);
        Assert.Equal(0, Thresholds.Parse("psi_fast_window_s=0").Value.PsiFastWindowS);
        Assert.Equal(1.5, Thresholds.Parse("psi_fast_window_s=1.5").Value.PsiFastWindowS);
    }

    [Theory]
    [InlineData("psi_fast_window_s=-1")]
    [InlineData("psi_fast_window_s=61")]
    [InlineData("psi_fast_window_s=abc")]
    [InlineData("psi_fast_window_s=")]
    public void Bad_psi_fast_window_s_keeps_the_default_and_reports(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(Thresholds.Default, v);
    }
}
