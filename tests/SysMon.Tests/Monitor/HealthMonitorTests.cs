using SysMon.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class HealthMonitorTests
{
    private readonly ManualTimeProvider _time = new(T0);

    private static Sample Ok() => Make(availablePct: 50);
    private static Sample Crit() => Make(availablePct: 5);

    private (HealthMonitor Monitor, List<HealthChange> Changes, List<Exception> Errors) Create(
        Func<Sample> source, int calm = 5, Thresholds? thresholds = null)
    {
        var errors = new List<Exception>();
        var monitor = new HealthMonitor(source, thresholds ?? Thresholds.Default, new PeakRing(100), _time, calm, errors.Add);
        var changes = new List<HealthChange>();
        monitor.Changed += changes.Add;
        return (monitor, changes, errors);
    }

    private static Func<Sample> Script(params Sample[] samples)
    {
        var i = 0;
        return () => samples[Math.Min(i++, samples.Length - 1)];
    }

    [Fact]
    public void Current_is_null_before_first_tick_and_set_after()
    {
        var (m, _, _) = Create(Script(Ok()));
        Assert.Null(m.Current);
        _time.Advance(TimeSpan.FromSeconds(3));
        m.Tick();
        Assert.NotNull(m.Current);
        Assert.Equal(HealthStatus.Ok, m.Current.Effective);
        Assert.Equal(HealthStatus.Ok, m.Current.Raw.Status);
        Assert.Equal(T0.AddSeconds(3), m.Current.At);
    }

    [Fact]
    public void Changed_fires_once_per_effective_change_with_from_and_to()
    {
        var (m, changes, _) = Create(Script(Ok(), Crit(), Crit(), Ok(), Ok(), Ok()), calm: 3);
        for (var i = 0; i < 6; i++) m.Tick();

        Assert.Equal(2, changes.Count);
        Assert.Equal((HealthStatus.Ok, HealthStatus.Critical), (changes[0].From, changes[0].To));
        Assert.Equal((HealthStatus.Critical, HealthStatus.Ok), (changes[1].From, changes[1].To));
        Assert.Equal(HealthStatus.Critical, changes[0].Snapshot.Effective);
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
    }

    [Fact]
    public void Current_is_already_the_new_snapshot_when_the_events_fire()
    {
        var (m, _, errors) = Create(Script(Crit(), Ok()), calm: 1);
        var seen = new List<HealthStatus?>();
        m.FirstSnapshot += s => Assert.Same(s, m.Current);
        m.Changed += c =>
        {
            Assert.Same(c.Snapshot, m.Current);
            seen.Add(m.Current?.Effective);
        };
        m.Tick();
        m.Tick();
        Assert.Equal([HealthStatus.Critical, HealthStatus.Ok], seen);
        Assert.Empty(errors); // a failed assertion in a handler would land here
    }

    [Fact]
    public void Effective_stays_high_while_raw_is_calm_but_not_long_enough()
    {
        var (m, changes, _) = Create(Script(Crit(), Ok(), Ok()), calm: 5);
        m.Tick();
        m.Tick();
        m.Tick();
        Assert.Single(changes);
        Assert.Equal(HealthStatus.Ok, m.Current!.Raw.Status);
        Assert.Equal(HealthStatus.Critical, m.Current.Effective);
    }

    [Fact]
    public void Transitions_land_in_the_peaks_with_raw_reasons()
    {
        var (m, _, _) = Create(Script(Ok(), Crit()));
        m.Tick();
        _time.Advance(TimeSpan.FromSeconds(1));
        m.Tick();

        var summary = m.Peaks.Summarize(TimeSpan.FromMinutes(1), _time.GetUtcNow());
        Assert.Equal(2, summary.SampleCount);
        var t = Assert.Single(summary.Transitions);
        Assert.Equal((HealthStatus.Ok, HealthStatus.Critical), (t.From, t.To));
        Assert.Equal(T0.AddSeconds(1), t.At);
        Assert.Contains("RAM available 5.0% (< 10%)", t.Reasons);
        Assert.Equal(HealthStatus.Critical, summary.WorstStatus);
    }

    [Fact]
    public void Throwing_sampler_reports_error_keeps_state_and_next_tick_works()
    {
        var calls = 0;
        var (m, changes, errors) = Create(() => ++calls == 2 ? throw new InvalidOperationException("boom") : Crit());

        m.Tick();
        var before = m.Current;
        m.Tick();
        Assert.Single(errors);
        Assert.IsType<InvalidOperationException>(errors[0]);
        Assert.Same(before, m.Current);

        m.Tick();
        Assert.NotSame(before, m.Current);
        Assert.Single(changes);
        Assert.Single(errors);
    }

    [Fact]
    public void Tick_never_throws_for_any_exception_type_even_without_onError()
    {
        var m = new HealthMonitor(() => throw new FormatException(), Thresholds.Default, new PeakRing(10), _time);
        m.Tick();
        Assert.Null(m.Current);
    }

    [Fact]
    public void Throwing_onError_does_not_escape()
    {
        var m = new HealthMonitor(() => throw new IOException(), Thresholds.Default, new PeakRing(10), _time,
            onError: _ => throw new InvalidOperationException());
        m.Tick();
    }

    [Fact]
    public void Throwing_handler_does_not_stop_other_handlers_or_the_tick()
    {
        var (m, _, errors) = Create(Script(Crit()));
        var second = new List<HealthChange>();
        m.Changed += _ => throw new InvalidOperationException("handler");
        m.Changed += second.Add;

        m.Tick();

        Assert.Single(second);
        Assert.Single(errors);
        Assert.NotNull(m.Current);
        Assert.Equal(HealthStatus.Critical, m.Current.Effective);
    }

    [Fact]
    public async Task RunAsync_ticks_repeatedly_and_completes_on_cancel()
    {
        var ticks = 0;
        var m = new HealthMonitor(() => { Interlocked.Increment(ref ticks); return Ok(); },
            Thresholds.Default, new PeakRing(100), TimeProvider.System);
        using var cts = new CancellationTokenSource();

        var run = m.RunAsync(TimeSpan.FromMilliseconds(20), cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref ticks) < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(Volatile.Read(ref ticks) >= 2);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.True(run.IsCompletedSuccessfully);
        Assert.NotNull(m.Current);
    }

    [Fact]
    public async Task RunAsync_with_already_cancelled_token_returns_normally()
    {
        var (m, _, _) = Create(Script(Ok()));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await m.RunAsync(TimeSpan.FromMilliseconds(20), cts.Token).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Oscillating_io_avg10_with_high_avg60_does_not_flap_and_clears_after_avg60_falls()
    {
        var avg10 = new double[] { 46.8, 8, 13, 7, 14, 6, 9, 5 };
        var samples = new List<Sample>();
        foreach (var v in avg10) samples.Add(Make(ioFull: v, ioFull60: 25));
        for (var i = 0; i < 6; i++) samples.Add(Make(ioFull: 2, ioFull60: 6));
        var (m, changes, _) = Create(Script([.. samples]), calm: 5);

        for (var i = 0; i < avg10.Length; i++) m.Tick();
        Assert.Single(changes);
        Assert.Equal(HealthStatus.Warn, m.Current!.Raw.Status);
        Assert.Equal(HealthStatus.Warn, m.Current.Effective);

        for (var i = 0; i < 4; i++) m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Raw.Status);
        Assert.Equal(HealthStatus.Warn, m.Current.Effective);
        m.Tick();
        m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.Equal(2, changes.Count);
        Assert.Equal((HealthStatus.Warn, HealthStatus.Ok), (changes[1].From, changes[1].To));
    }

    [Fact]
    public void Io_warning_clears_after_the_calm_samples_once_the_disk_is_idle_despite_a_high_avg60()
    {
        static Sample Io(double avg10, double avg60, double busy, double queue) =>
            Make(ioFull: avg10, ioFull60: avg60, busy: new DiskBusy(busy, busy, 97, queue, queue, 76));
        var samples = new List<Sample> { Io(37, 30, 97, 76), Io(15, 25, 60, 3) };   // image pull, then gate still holds
        samples.AddRange(Enumerable.Repeat(Io(15, 25, 3, 0), 6));                   // disk idle, avg60 still 25
        var (m, changes, _) = Create(Script([.. samples]), calm: 5);

        m.Tick();
        m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.True(m.Current.IoWarnActive);                       // held by avg60 while the gate holds
        for (var i = 0; i < 4; i++) m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);     // 4 of the 5 calm samples are being counted
        Assert.Equal([HealthAssessor.IoAdvice], m.Current.HeldAdvice);
        m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public void Avg60_decay_with_a_busy_blip_after_recovery_does_not_re_arm_the_io_warning()
    {
        // The VM trace: load, stop, effective ok, then avg60 still 10.7 while background disk activity blips to ~20%.
        static Sample Io(double avg10, double avg60, double max60) =>
            Make(ioFull: avg10, ioFull60: avg60, busy: new DiskBusy(max60, max60, max60));
        var samples = new List<Sample> { Io(40, 30, 90), Io(40, 35, 90) };       // load: ok -> warn
        samples.AddRange(Enumerable.Repeat(Io(3, 25, 90), 5));                   // dips: avg60 holds the warning
        samples.AddRange(Enumerable.Repeat(Io(1, 9, 0), 5));                     // avg60 below the limit: 5 calm samples
        samples.Add(Io(3.2, 10.7, 20));                                          // back to ok; blip with avg60 above again
        samples.Add(Io(2, 10.7, 20));
        samples.Add(Io(1, 9.5, 0));
        var (m, changes, _) = Create(Script([.. samples]), calm: 5);

        for (var i = 0; i < samples.Count; i++) m.Tick();

        Assert.Equal(2, changes.Count);
        Assert.Equal((HealthStatus.Ok, HealthStatus.Warn), (changes[0].From, changes[0].To));
        Assert.Equal((HealthStatus.Warn, HealthStatus.Ok), (changes[1].From, changes[1].To));
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.Empty(m.Current.Raw.Reasons);
    }

    [Fact]
    public void Held_advice_follows_the_last_assessment_that_justified_the_status_and_clears_on_ok()
    {
        var memWarn = Make(availablePct: 15);
        var ioWarn = Make(ioFull: 25, ioFull60: 30);
        var (m, _, _) = Create(Script(memWarn, ioWarn, ioWarn, Ok(), Ok(), Ok(), Ok(), Ok()), calm: 5);

        m.Tick();
        Assert.Equal([HealthAssessor.Advice], m.Current!.HeldAdvice);
        m.Tick();
        m.Tick();
        Assert.Equal([HealthAssessor.IoAdvice], m.Current!.HeldAdvice);

        for (var i = 0; i < 4; i++) m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.Equal([HealthAssessor.IoAdvice], m.Current.HeldAdvice);

        m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.Empty(m.Current.HeldAdvice);
    }

    [Fact]
    public void Held_advice_is_kept_when_the_raw_status_is_calmer_than_the_held_level()
    {
        var (m, _, _) = Create(Script(Make(availablePct: 5), Make(availablePct: 15)), calm: 5);
        m.Tick();
        m.Tick();
        Assert.Equal(HealthStatus.Critical, m.Current!.Effective);
        Assert.Equal([HealthAssessor.Advice], m.Current.HeldAdvice);
    }

    [Fact]
    public void Held_advice_is_empty_when_nothing_was_ever_raised()
    {
        var (m, _, _) = Create(Script(Ok()));
        m.Tick();
        Assert.Empty(m.Current!.HeldAdvice);
    }

    [Fact]
    public void Cpu_warn_is_held_with_cpu_advice_not_memory_advice_and_clears_after_calm_samples()
    {
        var cpuWarn = Make(cpuSome10: 90, cpuSome60: 70);
        var (m, changes, _) = Create(Script(cpuWarn, Ok(), Ok(), Ok(), Ok(), Ok()), calm: 5, thresholds: CpuWarnOn);

        m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.Equal([HealthAssessor.CpuAdvice], m.Current.HeldAdvice);

        for (var i = 0; i < 4; i++) m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
        Assert.Equal([HealthAssessor.CpuAdvice], m.Current.HeldAdvice);

        m.Tick();
        Assert.Equal(HealthStatus.Ok, m.Current!.Effective);
        Assert.Empty(m.Current.HeldAdvice);
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public void Cpu_alone_never_pushes_the_effective_status_to_critical()
    {
        var (m, _, _) = Create(Script(Make(cpuSome10: 100, cpuSome60: 100, cpuFull10: 100)), thresholds: CpuWarnOn);
        m.Tick();
        Assert.Equal(HealthStatus.Warn, m.Current!.Effective);
    }
}
