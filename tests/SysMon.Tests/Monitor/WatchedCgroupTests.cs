using System.Text.Json;
using SysMon.Events;
using SysMon.Hooks;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Payloads;
using SysMon.Protocol.Tools;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

/// <summary>A procfs root with cgroup2 files for watched-cgroup tests.</summary>
internal sealed class CgRoot : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "sysmon-watch-" + Guid.NewGuid().ToString("N"));

    public CgRoot()
    {
        Directory.CreateDirectory(Path.Combine(Root, "sys/fs/cgroup"));
        Directory.CreateDirectory(Path.Combine(Root, "proc"));
        File.Copy(Path.Combine(Fixture.Dir, "root", "proc", "meminfo"), Path.Combine(Root, "proc", "meminfo"));
    }

    private string Dir(string path) => Directory.CreateDirectory(Path.Combine(Root, "sys/fs/cgroup" + path)).FullName;

    public void Write(string cg, string file, string? content)
    {
        var path = Path.Combine(Dir(cg), file);
        if (content is null) File.Delete(path);
        else File.WriteAllText(path, content);
    }

    /// <summary>Writes the usual files; sizes in MiB. A null high/max is "max"; null swap writes no swap files.</summary>
    public void Slice(string cg, long currentMib, long inactiveFileMib = 0, long? highMib = null, long? maxMib = null,
        long oomKill = 0, double some10 = 0, long? swapCurrentMib = null, double full10 = 0, long fullTotalUs = 10)
    {
        const long M = 1024 * 1024;
        Write(cg, "memory.current", $"{currentMib * M}\n");
        Write(cg, "memory.high", highMib is { } h ? $"{h * M}\n" : "max\n");
        Write(cg, "memory.max", maxMib is { } m ? $"{m * M}\n" : "max\n");
        Write(cg, "memory.events", $"low 0\nhigh 3\nmax 2\noom 1\noom_kill {oomKill}\n");
        Write(cg, "memory.stat", $"anon {(currentMib - inactiveFileMib) * M}\nfile {inactiveFileMib * M}\ninactive_file {inactiveFileMib * M}\nactive_file 0\n");
        Write(cg, "memory.pressure", $"some avg10={some10:0.00} avg60=1.00 avg300=0.50 total=1000\nfull avg10={full10:0.00} avg60=0.00 avg300=0.00 total={fullTotalUs}\n");
        if (swapCurrentMib is { } s)
        {
            Write(cg, "memory.swap.current", $"{s * M}\n");
            Write(cg, "memory.swap.max", "max\n");
        }
    }

    public MetricsReader Reader() => new(new ProcFs(Root));

    public Sampler Sampler(TimeProvider time, params string[] paths) =>
        new(Reader(), time, watched: [.. paths.Select(p => WatchedCgroup.ParseList(p).Items[0])]);

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

public sealed class WatchedCgroupTests
{
    private const string User = "/user.slice/user-1001.slice";

    // ---- parsing ----

    [Theory]
    [InlineData("user-1001.slice", "/user.slice/user-1001.slice", "user-1001.slice")]
    [InlineData("a-b-c.slice", "/a.slice/a-b.slice/a-b-c.slice", "a-b-c.slice")]
    [InlineData("user.slice", "/user.slice", "user.slice")]
    [InlineData("-.slice", "/", "-.slice")]
    [InlineData("/user.slice/user-1001.slice", "/user.slice/user-1001.slice", "user-1001.slice")]
    [InlineData("/user.slice//user-1001.slice/", "/user.slice/user-1001.slice", "user-1001.slice")]
    [InlineData("/", "/", "/")]
    public void Items_are_paths_or_slice_names(string item, string path, string name)
    {
        var (items, warnings) = WatchedCgroup.ParseList(item);
        Assert.Empty(warnings);
        Assert.Equal(new WatchedCgroup(path, name), Assert.Single(items));
    }

    [Theory]
    [InlineData("foo.service")]
    [InlineData("user.slice/x")]
    [InlineData("/a/../b")]
    [InlineData("/a/./b")]
    [InlineData("a--b.slice")]
    [InlineData("-a.slice")]
    [InlineData("a b.slice")]
    [InlineData("..")]
    [InlineData("../x.slice")]
    public void Other_forms_get_one_warning_each_and_are_dropped(string item)
    {
        var (items, warnings) = WatchedCgroup.ParseList("user-1001.slice," + item);
        Assert.Equal(["/user.slice/user-1001.slice"], items.Select(i => i.Path));
        Assert.Contains(item, Assert.Single(warnings));
    }

    [Fact]
    public void Blank_is_empty_and_duplicates_collapse()
    {
        Assert.Empty(WatchedCgroup.ParseList(null).Items);
        Assert.Empty(WatchedCgroup.ParseList(" , ").Items);
        Assert.Single(WatchedCgroup.ParseList("user-1001.slice,/user.slice/user-1001.slice").Items);
    }

    [Fact]
    public void Config_reads_the_variable_and_warns_without_failing()
    {
        var (c, e) = SysMon.Hosting.SysMonConfig.Load([], n => n == "SYSMON_WATCH_CGROUPS" ? "user-1001.slice,foo.service" : null);
        Assert.Empty(e);
        Assert.Equal(["/user.slice/user-1001.slice"], c!.Watched.Select(w => w.Path));
        Assert.Contains(c.Warnings, w => w.Contains("foo.service", StringComparison.Ordinal));
        Assert.Empty(SysMon.Hosting.SysMonConfig.Load([], _ => null).Config!.Watched);
    }

    // ---- reading ----

    [Fact]
    public void Reader_reads_the_files_and_computes_the_working_set()
    {
        using var r = new CgRoot();
        r.Slice(User, currentMib: 1000, inactiveFileMib: 400, highMib: 2000, maxMib: 3000, oomKill: 2, some10: 4.5, swapCurrentMib: 100);
        var u = r.Reader().Watched(WatchedCgroup.ParseList(User).Items[0]);
        Assert.True(u.Present);
        Assert.Equal(1000L << 20, u.CurrentBytes);
        Assert.Equal(600L << 20, u.WorkingSetBytes);
        Assert.Equal("high", u.Limit);
        Assert.Equal(30, u.PctOfLimit);
        Assert.Equal(20, u.PctOfMax);
        Assert.Equal(100L << 20, u.SwapCurrentBytes);
        Assert.Null(u.SwapMaxBytes);
        Assert.Equal(new WatchedEvents(3, 2, 1, 2), u.Events);
        Assert.Equal(4.5, u.Psi!.Some!.Avg10);
    }

    [Fact]
    public void High_max_falls_back_to_memory_max_and_both_max_has_no_percentage()
    {
        using var r = new CgRoot();
        r.Slice(User, 900, maxMib: 1000);
        var u = r.Reader().Watched(WatchedCgroup.ParseList(User).Items[0]);
        Assert.Equal(("max", 90.0), (u.Limit, u.PctOfLimit));
        Assert.Null(u.HighBytes);
        r.Slice(User, 900);
        u = r.Reader().Watched(WatchedCgroup.ParseList(User).Items[0]);
        Assert.Null(u.Limit);
        Assert.Null(u.PctOfLimit);
        Assert.Null(u.SwapCurrentBytes);
    }

    [Fact]
    public void Working_set_is_at_least_zero_and_is_current_without_inactive_file()
    {
        var u = WatchedUsage.Absent(new WatchedCgroup("/x", "x")) with { Present = true, CurrentBytes = 100, InactiveFileBytes = 300 };
        Assert.Equal(0, u.WorkingSetBytes);
        Assert.Equal(100, (u with { InactiveFileBytes = null }).WorkingSetBytes);
    }

    // ---- assessment ----

    private static WatchedUsage W(double usedPct, double? maxMib = 1000, double? highMib = null, double some10 = 0, long oomIncrease = 0,
        string name = "user-1001.slice", bool present = true)
    {
        const long M = 1 << 20;
        var limitMib = highMib ?? maxMib;
        return new WatchedUsage("/user.slice/" + name, name, present, (long)(usedPct / 100 * (limitMib ?? 1000) * M), null, null, 0,
            highMib is { } h ? (long)(h * M) : null, maxMib is { } m ? (long)(m * M) : null, null, null, null,
            new PsiResource(new PsiLine(some10, 0, 0, 0), null), oomIncrease);
    }

    private static Assessment Assess(Sample s, HealthStatus active = HealthStatus.Ok, Thresholds? t = null) =>
        HealthAssessor.Assess(s, t ?? Thresholds.Default, sliceActive: active);

    private static Sample With(params WatchedUsage[] w) => Make() with { Watched = w };

    [Fact]
    public void Nothing_watched_changes_nothing()
    {
        var a = HealthAssessor.Assess(Make(), Thresholds.Default);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
        Assert.Empty(Make().Watched);
    }

    [Fact]
    public void Warn_at_slice_warn_of_memory_high_names_the_cgroup_and_the_limit()
    {
        var a = Assess(With(W(93, maxMib: 6144, highMib: 5500)));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal("cgroup user-1001.slice working set 93% of MemoryHigh (5.0 of 5.4 GiB)", a.Reasons[0]);
        Assert.Equal(HealthAssessor.SliceAdvice, a.Reasons[^1]);
        Assert.DoesNotContain(HealthAssessor.Advice, a.Reasons);
        Assert.Equal(HealthStatus.Ok, Assess(With(W(89.9, maxMib: 6144, highMib: 5500))).Status);
    }

    [Fact]
    public void Critical_at_slice_crit_of_memory_max_only_when_max_is_a_number()
    {
        // working set 96% of MemoryMax (6144 MiB) but only 5900/6144 of ... high is lower, so it is also above high
        var a = Assess(With(new WatchedUsage("/user.slice/user-1001.slice", "user-1001.slice", true, 5900L << 20, null, null, 0,
            5500L << 20, 6144L << 20, null, null, null, null)));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Equal("cgroup user-1001.slice working set 96% of MemoryMax (5.8 of 6.0 GiB)", a.Reasons[0]);
        Assert.Single(a.Reasons, r => r.StartsWith("cgroup", StringComparison.Ordinal));

        // memory.high only (max unlimited): 99% of high is a warning, never critical
        var b = Assess(With(W(99, maxMib: null, highMib: 1000)));
        Assert.Equal(HealthStatus.Warn, b.Status);

        // memory.max only: 96% is critical, 91% warn
        Assert.Equal(HealthStatus.Critical, Assess(With(W(96))).Status);
        Assert.Equal(HealthStatus.Warn, Assess(With(W(91))).Status);
    }

    [Fact]
    public void Both_max_has_no_limit_rule_but_psi_still_applies()
    {
        Assert.Equal(HealthStatus.Ok, Assess(With(W(99, maxMib: null))).Status);
        var a = Assess(With(W(99, maxMib: null, some10: 34)));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal("cgroup user-1001.slice memory PSI some avg10=34.0 (> 20)", a.Reasons[0]);
    }

    [Fact]
    public void A_cache_heavy_slice_at_99_percent_current_but_half_working_set_is_ok()
    {
        using var r = new CgRoot();
        r.Slice(User, currentMib: 990, inactiveFileMib: 490, highMib: 1000);
        var sample = Make() with { Watched = [r.Reader().Watched(WatchedCgroup.ParseList(User).Items[0])] };
        var a = Assess(sample);
        Assert.Equal(HealthStatus.Ok, a.Status);
        Assert.Empty(a.Reasons);
    }

    [Fact]
    public void Psi_some_over_the_host_limit_warns_and_never_goes_critical()
    {
        Assert.Equal(HealthStatus.Warn, Assess(With(W(10, some10: 99))).Status);
        Assert.Equal(HealthStatus.Ok, Assess(With(W(10, some10: 20))).Status);
    }

    [Fact]
    public void Absent_cgroups_are_silent()
    {
        var a = Assess(With(W(99, present: false), WatchedUsage.Absent(new WatchedCgroup("/x", "x"))));
        Assert.Equal(HealthStatus.Ok, a.Status);
    }

    [Fact]
    public void Oom_kill_increase_names_the_cgroup()
    {
        var a = Assess(With(W(10, oomIncrease: 1)));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal("cgroup user-1001.slice: 1 OOM kill inside it", a.Reasons[0]);
        Assert.Equal("cgroup user-1001.slice: 3 OOM kills inside it", Assess(With(W(10, oomIncrease: 3))).Reasons[0]);
    }

    [Fact]
    public void Band_holds_a_warn_until_the_value_is_band_below_the_threshold()
    {
        // warn at 90, band 2: a held warning releases below 88
        var inside = Assess(With(W(89)), HealthStatus.Warn);
        Assert.Equal(HealthStatus.Ok, inside.Status);
        Assert.Equal(HealthStatus.Warn, inside.Hold);
        Assert.Equal(HealthStatus.Warn, inside.SliceLevel);
        Assert.Contains(inside.Notes, n => n.Contains("slice_warn", StringComparison.Ordinal));
        Assert.Equal(HealthStatus.Ok, Assess(With(W(87.9)), HealthStatus.Warn).Held);
        Assert.Equal(HealthStatus.Ok, Assess(With(W(89)), HealthStatus.Ok).Held); // not active: no hold
        Assert.Equal(HealthStatus.Ok, Assess(With(W(89)), HealthStatus.Warn, Thresholds.Default with { SliceBand = 0 }).Held);
    }

    [Fact]
    public void Band_holds_a_critical_until_the_value_is_band_below_slice_crit()
    {
        var inside = Assess(With(W(94)), HealthStatus.Critical);
        Assert.Equal(HealthStatus.Warn, inside.Status);
        Assert.Equal(HealthStatus.Critical, inside.Held);
        Assert.Equal(HealthStatus.Warn, Assess(With(W(92.9)), HealthStatus.Critical).Held);
        Assert.Equal(HealthStatus.Warn, Assess(With(W(94)), HealthStatus.Warn).Held);
    }

    // ---- a stalled cgroup ----

    private static WatchedUsage Stalled(double full10, double usedPct = 50, double? highMib = null, double? maxMib = 1000,
        double? rate = null, double some10 = 0)
    {
        var w = W(usedPct, maxMib, highMib, some10);
        return w with { Psi = new PsiResource(new PsiLine(some10, 0, 0, 0), new PsiLine(full10, 0, 0, 0)), StallRatePct = rate };
    }

    [Fact]
    public void Full_avg10_over_psi_full_crit_is_a_critical_stall_with_the_slice_advice()
    {
        var a = Assess(With(Stalled(99, usedPct: 50, some10: 99)));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Equal("cgroup user-1001.slice memory PSI full avg10=99.0 (> 10): stalled", a.Reasons[0]);
        Assert.Equal(HealthAssessor.SliceAdvice, a.Reasons[^1]);
        Assert.DoesNotContain(a.Reasons, r => r.Contains("some avg10", StringComparison.Ordinal));
        Assert.DoesNotContain(HealthAssessor.Advice, a.Reasons);
    }

    [Fact]
    public void A_stall_at_memory_high_says_so_and_that_the_kernel_does_not_kill()
    {
        var a = Assess(With(Stalled(99, usedPct: 110, highMib: 3072, maxMib: 3584)));
        Assert.Equal(HealthStatus.Critical, a.Status);
        Assert.Contains("cgroup user-1001.slice stalled at MemoryHigh: memory PSI full avg10=99.0 (> 10), working set 3.3 of 3.0 GiB; "
            + "the kernel throttles here and does not OOM-kill until MemoryMax", a.Reasons);
        // below MemoryHigh the generic text applies
        Assert.Contains("cgroup user-1001.slice memory PSI full avg10=99.0 (> 10): stalled",
            Assess(With(Stalled(99, usedPct: 80, highMib: 3072, maxMib: 3584))).Reasons);
    }

    [Fact]
    public void Full_avg10_at_or_below_psi_full_crit_is_not_critical_and_some_still_warns()
    {
        Assert.Equal(HealthStatus.Ok, Assess(With(Stalled(10))).Status);
        var a = Assess(With(Stalled(10, some10: 50)));
        Assert.Equal(HealthStatus.Warn, a.Status);
        Assert.Equal("cgroup user-1001.slice memory PSI some avg10=50.0 (> 20)", a.Reasons[0]);
    }

    [Fact]
    public void A_decaying_full_avg10_with_no_recent_stall_is_not_counted_and_leaves_a_note()
    {
        var a = Assess(With(Stalled(40, rate: 0, some10: 30)));
        Assert.Equal(HealthStatus.Warn, a.Status); // the some rule is unchanged
        Assert.DoesNotContain(a.Reasons, r => r.Contains("full", StringComparison.Ordinal));
        Assert.Contains("cgroup user-1001.slice memory PSI full avg10=40.0 is still decaying, but the stall rate since the previous sample is 0.0% (< 10): not counted",
            a.Notes);
        Assert.Equal(HealthStatus.Ok, Assess(With(Stalled(40, rate: 9.9))).Status);
        Assert.Equal(HealthStatus.Critical, Assess(With(Stalled(40, rate: 10))).Status); // still stalling
        Assert.Equal(HealthStatus.Critical, Assess(With(Stalled(40, rate: null))).Status); // unknown: trust avg10
    }

    [Fact]
    public void The_held_advice_of_a_stall_is_the_slice_advice()
    {
        var (m, _) = Monitor(i => With(Stalled(i == 0 ? 99 : 0)));
        m.Tick();
        Assert.Equal(HealthStatus.Critical, m.Current!.Effective);
        Assert.Contains(HealthAssessor.SliceAdvice, m.Current.HeldAdvice);
        m.Tick();
        Assert.Equal(HealthStatus.Critical, m.Current!.Effective);
        var reasons = HealthReasons.Combine(HealthStatus.Critical, m.Current.Raw, m.Current.Effective, m.Current.HeldAdvice);
        Assert.Contains(HealthAssessor.SliceAdvice, reasons);
        Assert.DoesNotContain(HealthAssessor.Advice, reasons);
    }

    [Fact]
    public void The_sampler_measures_the_stall_rate_between_monitor_ticks_and_a_tool_call_does_not_move_the_baseline()
    {
        using var r = new CgRoot();
        var time = new ManualTimeProvider(T0);
        r.Slice(User, 100, full10: 50, fullTotalUs: 1_000_000);
        var s = r.Sampler(time, User);
        Assert.Null(s.Take().Watched[0].StallRatePct); // first observation: no baseline
        time.Advance(TimeSpan.FromSeconds(2));
        r.Slice(User, 100, full10: 50, fullTotalUs: 1_500_000); // 0.5 s stalled in 2 s = 25%
        Assert.Null(s.Take(freshDisks: false).Watched[0].StallRatePct); // a tool call never measures: no monitor rate yet
        Assert.Equal(25, s.Take().Watched[0].StallRatePct!.Value, 3); // the tool call did not move the baseline
        Assert.Equal(25, s.Take(freshDisks: false).Watched[0].StallRatePct!.Value, 3); // now it reuses the monitor's rate
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, s.Take().Watched[0].StallRatePct!.Value, 3); // the stalls stopped
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Null(s.Take().Watched[0].StallRatePct); // under half a second: not judged
        time.Advance(TimeSpan.FromSeconds(1));
        r.Slice(User, 100, full10: 50, fullTotalUs: 5); // counter went backwards
        Assert.Null(s.Take().Watched[0].StallRatePct);
    }

    [Fact]
    public void A_tool_call_uses_the_monitors_last_stall_rate_while_it_is_fresh()
    {
        using var r = new CgRoot();
        var time = new ManualTimeProvider(T0);
        r.Slice(User, 100, full10: 12.8, fullTotalUs: 1_000_000);
        var s = r.Sampler(time, User);
        Assert.Null(s.Take(freshDisks: false).Watched[0].StallRatePct); // no monitor rate yet: avg10 decides
        s.Take();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(s.Take(freshDisks: false).Watched[0].StallRatePct); // the monitor has only a baseline
        time.Advance(TimeSpan.FromSeconds(1));
        s.Take(); // the stall is over: rate 0
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(0, s.Take(freshDisks: false).Watched[0].StallRatePct!.Value, 3); // interval < 0.5 s, still the monitor's rate
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.Null(s.Take(freshDisks: false).Watched[0].StallRatePct); // stale: back to avg10
    }

    [Fact]
    public void The_stall_rate_is_capped_at_100()
    {
        using var r = new CgRoot();
        var time = new ManualTimeProvider(T0);
        r.Slice(User, 100, full10: 50, fullTotalUs: 0);
        var s = r.Sampler(time, User);
        s.Take();
        time.Advance(TimeSpan.FromSeconds(2));
        r.Slice(User, 100, full10: 50, fullTotalUs: 2_005_000); // jitter: 100.25%
        Assert.Equal(100, s.Take().Watched[0].StallRatePct!.Value, 3);
    }

    [Fact]
    public void A_cgroup_whose_stalls_stopped_leaves_critical_on_the_decay_through_the_sampler()
    {
        using var r = new CgRoot();
        var time = new ManualTimeProvider(T0);
        r.Slice(User, 100, full10: 99, fullTotalUs: 1_000_000);
        var s = r.Sampler(time, User);
        var first = HealthAssessor.Assess(s.Take(), Thresholds.Default);
        Assert.Equal(HealthStatus.Critical, first.Status); // no rate yet: avg10 decides
        time.Advance(TimeSpan.FromSeconds(1));
        var second = HealthAssessor.Assess(s.Take(), Thresholds.Default);
        Assert.Equal(HealthStatus.Ok, second.Status); // avg10 still 99, total did not grow
        Assert.Single(second.Notes, n => n.Contains("still decaying", StringComparison.Ordinal));
    }

    // ---- the monitor: hysteresis, held advice, oom ----

    private static (HealthMonitor Monitor, ManualTimeProvider Time) Monitor(Func<int, Sample> script)
    {
        var time = new ManualTimeProvider(T0);
        var i = 0;
        return (new HealthMonitor(() => script(i++), Thresholds.Default, new PeakRing(100), time), time);
    }

    [Fact]
    public void An_oom_kill_warns_holds_for_five_calm_samples_and_keeps_the_slice_advice()
    {
        var (m, _) = Monitor(i => With(W(10, oomIncrease: i == 1 ? 1 : 0)));
        m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        for (var calm = 1; calm <= 4; calm++)
        {
            m.Tick();
            Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
            var reasons = HealthReasons.Combine(HealthStatus.Warn, m.Current.Raw, m.Current.Effective, m.Current.HeldAdvice);
            Assert.Contains(HealthAssessor.SliceAdvice, reasons);
            Assert.DoesNotContain(HealthAssessor.Advice, reasons);
            Assert.Contains(reasons, r => r.StartsWith("recovering", StringComparison.Ordinal));
        }

        m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.Empty(m.Current.HeldAdvice);
    }

    [Fact]
    public void The_sampler_turns_a_growing_oom_kill_counter_into_a_one_tick_increase()
    {
        using var r = new CgRoot();
        var time = new ManualTimeProvider(T0);
        r.Slice(User, 100, oomKill: 4);
        var s = r.Sampler(time, User);
        Assert.Equal(0, s.Take().Watched[0].OomKillIncrease);
        r.Slice(User, 100, oomKill: 6);
        Assert.Equal(2, s.Take(freshDisks: false).Watched[0].OomKillIncrease); // a tool call peeks without moving the baseline
        Assert.Equal(2, s.Take().Watched[0].OomKillIncrease);
        Assert.Equal(0, s.Take().Watched[0].OomKillIncrease);
    }

    [Fact]
    public void A_missing_cgroup_is_not_present_without_error_and_appears_later()
    {
        using var r = new CgRoot();
        var time = new ManualTimeProvider(T0);
        var s = r.Sampler(time, User);
        var errors = new List<Exception>();
        var m = new HealthMonitor(s.Take, Thresholds.Default, new PeakRing(100), time, onError: errors.Add);
        m.Tick();
        Assert.Empty(errors);
        var u = Assert.Single(m.Current!.Sample.Watched);
        Assert.False(u.Present);
        Assert.Null(u.CurrentBytes);
        using var doc = JsonDocument.Parse(JsonOut.Write(w => HealthPayload.Write(w, new HealthReport(HealthStatus.Ok, HealthStatus.Ok, null, [], m.Current.Sample))));
        var j = doc.RootElement.GetProperty("watched")[0];
        Assert.False(j.GetProperty("present").GetBoolean());
        Assert.Equal(JsonValueKind.Null, j.GetProperty("working_set_mib").ValueKind);
        Assert.Equal(JsonValueKind.Null, j.GetProperty("events").ValueKind);

        r.Slice(User, 970, highMib: 1000); // login: the slice appears
        time.Advance(TimeSpan.FromSeconds(1));
        m.Tick();
        Assert.True(m.Current!.Sample.Watched[0].Present);
        Assert.Equal(HealthStatus.Warn, m.Current.Effective);
        Assert.Empty(errors);
    }

    // ---- payloads ----

    [Fact]
    public void Health_payload_has_watched_empty_by_default_and_the_full_shape_when_configured()
    {
        using var empty = JsonDocument.Parse(JsonOut.Write(w => HealthPayload.Write(w, new HealthReport(HealthStatus.Ok, HealthStatus.Ok, null, [], Make()))));
        Assert.Equal(0, empty.RootElement.GetProperty("watched").GetArrayLength());

        using var r = new CgRoot();
        r.Slice(User, 1000, inactiveFileMib: 200, highMib: 2000, maxMib: 3000, oomKill: 1, some10: 12.345, swapCurrentMib: 64);
        var sample = Make() with { Watched = [r.Reader().Watched(WatchedCgroup.ParseList(User).Items[0])] };
        using var doc = JsonDocument.Parse(JsonOut.Write(w => HealthPayload.Write(w, new HealthReport(HealthStatus.Ok, HealthStatus.Ok, null, [], sample))));
        var j = doc.RootElement.GetProperty("watched")[0];
        Assert.Equal(User, j.GetProperty("cgroup").GetString());
        Assert.Equal("user-1001.slice", j.GetProperty("name").GetString());
        Assert.Equal(1000, j.GetProperty("memory_current_mib").GetDouble());
        Assert.Equal(800, j.GetProperty("working_set_mib").GetDouble());
        Assert.Equal(2000, j.GetProperty("memory_high_mib").GetDouble());
        Assert.Equal(3000, j.GetProperty("memory_max_mib").GetDouble());
        Assert.Equal(64, j.GetProperty("swap_current_mib").GetDouble());
        Assert.Equal(JsonValueKind.Null, j.GetProperty("swap_max_mib").ValueKind);
        Assert.Equal("high", j.GetProperty("limit").GetString());
        Assert.Equal(40, j.GetProperty("pct_of_limit").GetDouble());
        Assert.Equal(1, j.GetProperty("events").GetProperty("oom_kill").GetInt64());
        Assert.Equal(12.35, j.GetProperty("psi_memory").GetProperty("some_avg10").GetDouble(), 2);
        Assert.Equal(JsonValueKind.Null, j.GetProperty("stall_rate_pct").ValueKind);
        using var withRate = JsonDocument.Parse(JsonOut.Write(w => HealthPayload.Write(w, new HealthReport(HealthStatus.Ok, HealthStatus.Ok, null, [],
            Make() with { Watched = [sample.Watched[0] with { StallRatePct = 12.3456 }] }))));
        Assert.Equal(12.35, withRate.RootElement.GetProperty("watched")[0].GetProperty("stall_rate_pct").GetDouble(), 2);

        // every property the schema requires is there, and no other
        using var schema = JsonDocument.Parse(Schemas.HealthOutput);
        var item = schema.RootElement.GetProperty("properties").GetProperty("watched").GetProperty("items");
        Assert.Equal(item.GetProperty("properties").EnumerateObject().Select(e => e.Name).Order(),
            j.EnumerateObject().Select(p => p.Name).Order());
        Assert.Contains("watched", schema.RootElement.GetProperty("properties").EnumerateObject().Select(e => e.Name));
    }

    [Fact]
    public void Peaks_keep_per_cgroup_maxima_and_the_kills_of_the_window()
    {
        var ring = new PeakRing(100);
        ring.Add(With(W(50, some10: 3)) with { At = T0 }, HealthStatus.Ok);
        ring.Add(With(W(95, some10: 40, oomIncrease: 2)) with { At = T0.AddSeconds(1) }, HealthStatus.Ok);
        ring.Add(With(W(60, some10: 1, oomIncrease: 1)) with { At = T0.AddSeconds(2) }, HealthStatus.Ok);
        var s = ring.Summarize(TimeSpan.FromMinutes(5), T0.AddSeconds(3));
        var p = Assert.Single(s.Watched!);
        Assert.Equal(("user-1001.slice", 3L), (p.Name, p.OomKills));
        Assert.Equal(950, p.MaxWorkingSetMib, 0.5);
        Assert.Equal(95, p.MaxPctOfLimit!.Value, 0.1);
        Assert.Equal(40, p.MaxPsiSomeAvg10);

        using var doc = JsonDocument.Parse(JsonOut.Write(w => PeaksPayload.Write(w, s)));
        var j = doc.RootElement.GetProperty("watched")[0];
        using var schema = JsonDocument.Parse(Schemas.PeaksOutput);
        var item = schema.RootElement.GetProperty("properties").GetProperty("watched").GetProperty("items");
        Assert.Equal(item.GetProperty("properties").EnumerateObject().Select(e => e.Name).Order(), j.EnumerateObject().Select(x => x.Name).Order());
        Assert.Empty(new PeakRing(10).Summarize(TimeSpan.FromMinutes(5), T0).Watched!);
    }

    [Fact]
    public void Event_snapshots_carry_the_watched_cgroups_and_survive_the_store_format()
    {
        var snapshot = EventSnapshot.Empty with { Watched = [new EventWatched("user-1001.slice", 812.5, 91.2)] };
        var e = new SysEvent(T0, SysEvent.StatusKind, "ok", "warn", ["r"], null, snapshot);
        var line = JsonOut.Write(w => EventJson.Write(w, e));
        var back = EventJson.TryParse(line)!;
        Assert.Equal(new EventWatched("user-1001.slice", 812.5, 91.2), Assert.Single(back.Snapshot.Watched));
        Assert.Empty(EventSnapshot.Empty.Watched);
    }

    // ---- hooks ----

    [Fact]
    public void A_critical_slice_makes_the_effective_status_critical_and_the_hook_denies_heavy_commands()
    {
        using var r = new CgRoot();
        r.Slice(User, currentMib: 980, highMib: 1000, maxMib: 1000);
        var time = new ManualTimeProvider(T0);
        var sampler = r.Sampler(time, User);
        var monitor = new HealthMonitor(sampler.Take, Thresholds.Default, new PeakRing(10), time);
        monitor.Tick();
        // the fixture meminfo alone is ok: only the slice is critical
        Assert.Equal(HealthStatus.Ok, HealthAssessor.Assess(Make(), Thresholds.Default).Status);
        var report = new HealthService(sampler, Thresholds.Default, monitor).Check();
        Assert.Equal(HealthStatus.Critical, report.Status);
        Assert.Contains(report.Reasons, x => x.Contains("of MemoryMax", StringComparison.Ordinal));
        Assert.Contains(HealthAssessor.SliceAdvice, report.Reasons);

        var settings = HookSettings.Load(_ => null);
        var decision = HookDecider.Decide(HookClientKind.Claude, HookEvent.PreToolUse, new HookInput("PreToolUse", "Bash", "docker run x"),
            new HookHealth(report.Status.ToWire(), report.Reasons), null, HookState.Empty, T0, settings);
        Assert.True(decision.Output!.Deny);
        Assert.Contains("MemoryMax", decision.Output.Text, StringComparison.Ordinal);
    }

    // ---- thresholds ----

    [Fact]
    public void Slice_thresholds_default_and_parse()
    {
        var d = Thresholds.Default;
        Assert.Equal([90, 95, 2], [d.SliceWarnPct, d.SliceCritPct, d.SliceBand]);
        var (v, errors) = Thresholds.Parse("slice_warn=80,slice_crit=99.5,slice_band=0");
        Assert.Empty(errors);
        Assert.Equal([80, 99.5, 0], [v.SliceWarnPct, v.SliceCritPct, v.SliceBand]);
        Assert.Equal(100, Thresholds.Parse("slice_crit=100").Value.SliceCritPct);
    }

    [Theory]
    [InlineData("slice_warn=101")]
    [InlineData("slice_warn=x")]
    [InlineData("slice_crit=-1")]
    [InlineData("slice_band=51")]
    public void Bad_slice_values_keep_the_default_and_report(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(Thresholds.Default, v);
    }

    [Theory]
    [InlineData("slice_warn=100,slice_crit=100")]
    [InlineData("slice_warn=97")]
    [InlineData("slice_warn=80,slice_crit=70")]
    public void An_unordered_slice_pair_resets_both_like_the_ram_pair(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Contains("slice", Assert.Single(errors), StringComparison.Ordinal);
        Assert.Equal([90, 95], [v.SliceWarnPct, v.SliceCritPct]);
    }
}
