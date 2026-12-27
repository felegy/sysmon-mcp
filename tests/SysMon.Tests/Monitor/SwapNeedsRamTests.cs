using SysMon.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class SwapNeedsRamTests
{
    private static readonly Thresholds D = Thresholds.Default;

    private static Assessment A(double ram, double? swap, Thresholds? t = null, bool active = false) =>
        HealthAssessor.Assess(Make(availablePct: ram, swapFreePct: swap), t ?? D, swapWarnActive: active);

    private static void AssertWarns(Assessment a)
    {
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal(["swap free 8.2% (< 15%)", HealthAssessor.Advice], a.Reasons);
        Assert.Empty(a.Notes);
        Assert.True(a.SwapWarning);
    }

    private static void AssertOnlyNote(Assessment a, string note)
    {
        Assert.Equal((HealthStatus.Ok, HealthStatus.Ok, false), (a.Status, a.Held, a.SwapWarning));
        Assert.Empty(a.Reasons);
        Assert.Equal([note], a.Notes);
    }

    [Fact]
    public void Full_swap_with_plenty_of_ram_is_only_a_note() =>
        AssertOnlyNote(A(88.5, 8.2), "swap free 8.2% (< 15%) but RAM available 88.5% (>= 40%): not counted");

    [Fact]
    public void Full_swap_with_little_ram_warns() => AssertWarns(A(30, 8.2));

    [Fact]
    public void The_limit_is_exactly_twice_ram_warn()
    {
        AssertWarns(A(39.99, 8.2));
        AssertOnlyNote(A(40, 8.2), "swap free 8.2% (< 15%) but RAM available 40.0% (>= 40%): not counted");
        AssertWarns(A(49.99, 8.2, D with { RamWarnPct = 25 }));
        Assert.Equal(HealthStatus.Ok, A(50, 8.2, D with { RamWarnPct = 25 }).Status);
    }

    [Theory]
    [InlineData(0)]     // off: swap counts on its own
    [InlineData(50.5)]  // the limit is above 100%
    public void Without_a_reachable_ram_limit_swap_always_counts(double ramWarn) =>
        AssertWarns(A(100, 8.2, D with { RamWarnPct = ramWarn, RamCritPct = 0 }));

    [Fact]
    public void With_ram_warn_off_the_swap_band_does_not_look_at_the_ram()
    {
        var a = A(100, 16, D with { RamWarnPct = 0, RamCritPct = 0 }, active: true);
        Assert.Equal((HealthStatus.Ok, HealthStatus.Warn, true), (a.Status, a.Held, a.SwapWarning));
    }

    [Theory]
    [InlineData(null, 15)]  // no swap
    [InlineData(0.0, 0)]    // swap_warn off
    [InlineData(15.0, 15)]  // enough swap
    public void There_is_no_note_when_swap_is_not_low(double? swap, double swapWarn)
    {
        foreach (var ram in new[] { 30, 41, 88.5 })
        {
            var a = A(ram, swap, D with { SwapWarnPct = swapWarn });
            Assert.Equal(HealthStatus.Ok, a.Status);
            Assert.Empty(a.Notes);
        }
    }

    [Theory]
    [InlineData(40)]
    [InlineData(41.99)]
    public void Ram_just_above_the_limit_holds_a_swap_warning_in_effect(double ram)
    {
        var a = A(ram, 8.2, active: true);
        Assert.Equal((HealthStatus.Ok, HealthStatus.Warn, true), (a.Status, a.Held, a.SwapWarning));
        Assert.Empty(a.Reasons);
        var shown = ram == 40 ? "40.0" : "41.9";
        Assert.Equal([$"swap free 8.2% (< 15%) and RAM available {shown}% is within 2 pp of the RAM limit of swap_warn (40%): not counted as recovered yet"], a.Notes);
    }

    [Fact]
    public void The_ram_band_ends_at_limit_plus_band_and_needs_a_warning_in_effect()
    {
        AssertOnlyNote(A(42, 8.2, active: true), "swap free 8.2% (< 15%) but RAM available 42.0% (>= 40%): not counted");
        AssertOnlyNote(A(41, 8.2), "swap free 8.2% (< 15%) but RAM available 41.0% (>= 40%): not counted");
        AssertOnlyNote(A(40, 8.2, D with { RamBand = 0 }, active: true), "swap free 8.2% (< 15%) but RAM available 40.0% (>= 40%): not counted");
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(41, true)]   // both values are inside their bands
    [InlineData(42, false)]
    [InlineData(88.5, false)]
    public void The_swap_band_does_not_hold_with_plenty_of_ram(double ram, bool held)
    {
        var a = A(ram, 16, active: true);
        Assert.Equal((held ? HealthStatus.Warn : HealthStatus.Ok, held), (a.Held, a.SwapWarning));
        Assert.Equal(held ? ["swap free 16.0% is within 2 pp of swap_warn (15%): not counted as recovered yet"] : [], a.Notes);
    }

    [Fact]
    public void The_monitor_recovers_when_ram_is_free_again_although_swap_stays_full()
    {
        var time = new ManualTimeProvider(T0);
        var ram = 0.0;
        var monitor = new HealthMonitor(() => Make(availablePct: ram, swapFreePct: 8.2, at: time.GetUtcNow()),
            D with { RamDropPp = 0 }, new PeakRing(1000), time);
        var changes = new List<HealthChange>();
        monitor.Changed += changes.Add;
        HealthStatus Step(double pct)
        {
            ram = pct;
            monitor.Tick();
            time.Advance(TimeSpan.FromSeconds(1));
            return monitor.Current!.Effective;
        }

        Assert.Equal(HealthStatus.Warn, Step(39));
        for (var i = 0; i < 10; i++) Assert.Equal(HealthStatus.Warn, Step(i % 2 == 0 ? 41 : 39.5));   // bounces around the limit
        for (var i = 0; i < 10; i++) Assert.Equal(HealthStatus.Warn, Step(41));                       // inside the band: never calm
        Assert.Single(changes);
        for (var i = 0; i < 4; i++) Assert.Equal(HealthStatus.Warn, Step(88.5));
        Assert.Equal(HealthStatus.Ok, Step(88.5));
        for (var i = 0; i < 10; i++) Assert.Equal(HealthStatus.Ok, Step(41));                         // the band does not start a warning
        Assert.Equal(2, changes.Count);
    }
}
