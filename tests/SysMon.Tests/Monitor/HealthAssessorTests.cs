using SysMon.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class HealthAssessorTests
{
    private static Assessment A(Sample s, Thresholds? t = null) => HealthAssessor.Assess(s, t ?? Thresholds.Default);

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
        Assert.Equal("swap free 14.9% (< 15%)", A(Make(swapFreePct: 14.99)).Reasons[0]);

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
        Assert.Equal(expected, A(Make(swapFreePct: pct)).Status);

    [Fact]
    public void Swap_reason_text()
    {
        var a = A(Make(swapFreePct: 12.0));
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
            "reduce parallel containers/jobs; earlyoom kills the largest process at ~5% free RAM and ~10% free swap",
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
    public void Null_psi_or_null_lines_are_skipped_silently()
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
}
