using SysMon.Monitor;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class PeakRingTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static DateTimeOffset At(int sec) => T0.AddSeconds(sec);

    [Fact]
    public void Empty_ring_gives_nulls()
    {
        var s = new PeakRing(10).Summarize(TimeSpan.FromMinutes(5), T0);
        Assert.Equal(0, s.SampleCount);
        Assert.Equal(300, s.WindowSeconds);
        Assert.Null(s.MinRamAvailablePct);
        Assert.Null(s.MinRamAvailableMib);
        Assert.Null(s.MinSwapFreePct);
        Assert.Null(s.MaxPsiSomeAvg10);
        Assert.Null(s.MaxPsiFullAvg10);
        Assert.Null(s.KernelOomKills);
        Assert.Equal(HealthStatus.Ok, s.WorstStatus);
        Assert.Empty(s.Transitions);
    }

    [Fact]
    public void Tracks_the_largest_server_rss_in_the_window()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(at: At(0), serverRssBytes: 50L << 20), HealthStatus.Ok);
        ring.Add(Make(at: At(10), serverRssBytes: 30L << 20), HealthStatus.Ok);
        ring.Add(Make(at: At(11)), HealthStatus.Ok);
        Assert.Equal(50, ring.Summarize(Hour, At(11)).MaxServerRssMib!.Value, 6);
        Assert.Equal(30, ring.Summarize(TimeSpan.FromSeconds(5), At(11)).MaxServerRssMib!.Value, 6);
        Assert.Null(new PeakRing(10).Summarize(Hour, At(11)).MaxServerRssMib);
    }

    [Fact]
    public void Aggregates_min_max_and_worst()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(availablePct: 50, swapFreePct: 80, some: 5, full: 1, at: At(0)), HealthStatus.Ok);
        ring.Add(Make(availablePct: 8, swapFreePct: 40, some: 30, full: 12, at: At(1)), HealthStatus.Critical);
        ring.Add(Make(availablePct: 30, swapFreePct: 60, some: 10, full: 2, at: At(2)), HealthStatus.Warn);

        var s = ring.Summarize(Hour, At(2));
        Assert.Equal(3, s.SampleCount);
        Assert.Equal(8, s.MinRamAvailablePct!.Value, 6);
        Assert.Equal(80_000 / (1024.0 * 1024.0), s.MinRamAvailableMib!.Value, 6);
        Assert.Equal(40, s.MinSwapFreePct!.Value, 6);
        Assert.Equal(30, s.MaxPsiSomeAvg10);
        Assert.Equal(12, s.MaxPsiFullAvg10);
        Assert.Equal(HealthStatus.Critical, s.WorstStatus);
    }

    [Fact]
    public void Samples_without_memory_or_psi_are_counted_but_do_not_contribute()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(memory: false, psi: false, at: At(0)), HealthStatus.Ok);
        var s = ring.Summarize(Hour, At(0));
        Assert.Equal(1, s.SampleCount);
        Assert.Null(s.MinRamAvailablePct);
        Assert.Null(s.MaxPsiFullAvg10);
    }

    [Fact]
    public void No_swap_gives_null_min_swap()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(swapFreePct: null, at: At(0)), HealthStatus.Ok);
        Assert.Null(ring.Summarize(Hour, At(0)).MinSwapFreePct);
    }

    [Fact]
    public void Wraps_around_beyond_capacity_keeping_the_newest()
    {
        var ring = new PeakRing(3);
        for (var i = 0; i < 7; i++) ring.Add(Make(availablePct: 10 + i, at: At(i)), HealthStatus.Ok);

        var s = ring.Summarize(Hour, At(6));
        Assert.Equal(3, s.SampleCount);
        Assert.Equal(14, s.MinRamAvailablePct!.Value, 6); // samples 4,5,6 survive -> 14,15,16
    }

    [Fact]
    public void Window_filters_by_timestamp_inclusive()
    {
        var ring = new PeakRing(100);
        for (var i = 0; i <= 100; i++) ring.Add(Make(availablePct: 100 - i, at: At(i)), HealthStatus.Ok);

        var s = ring.Summarize(TimeSpan.FromSeconds(10), At(100));
        Assert.Equal(11, s.SampleCount); // At >= now - window: 90..100
        Assert.Equal(0, s.MinRamAvailablePct!.Value, 6);

        var s2 = ring.Summarize(TimeSpan.FromSeconds(10), At(50));
        Assert.Equal(61, s2.SampleCount); // only a lower bound: 40..100
        Assert.Equal(0, s2.MinRamAvailablePct!.Value, 6);
    }

    [Fact]
    public void Old_critical_outside_window_is_ignored_for_worst()
    {
        var ring = new PeakRing(100);
        ring.Add(Make(at: At(0)), HealthStatus.Critical);
        ring.Add(Make(at: At(100)), HealthStatus.Ok);
        Assert.Equal(HealthStatus.Ok, ring.Summarize(TimeSpan.FromSeconds(10), At(100)).WorstStatus);
        Assert.Equal(HealthStatus.Critical, ring.Summarize(TimeSpan.FromSeconds(200), At(100)).WorstStatus);
    }

    [Fact]
    public void Window_is_clamped()
    {
        var ring = new PeakRing(10);
        Assert.Equal(1, ring.Summarize(TimeSpan.Zero, T0).WindowSeconds);
        Assert.Equal(1, ring.Summarize(TimeSpan.FromSeconds(-5), T0).WindowSeconds);
        Assert.Equal(3600, ring.Summarize(TimeSpan.FromDays(2), T0).WindowSeconds);
        Assert.Equal(TimeSpan.FromHours(1), PeakRing.MaxWindow);
    }

    [Fact]
    public void Kernel_oom_kills_is_newest_minus_oldest_in_window()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(oom: 3, at: At(0)), HealthStatus.Ok);
        ring.Add(Make(oom: 5, at: At(10)), HealthStatus.Ok);
        ring.Add(Make(oom: 9, at: At(20)), HealthStatus.Ok);

        Assert.Equal(6, ring.Summarize(Hour, At(20)).KernelOomKills);
        Assert.Equal(4, ring.Summarize(TimeSpan.FromSeconds(10), At(20)).KernelOomKills);
        Assert.Null(ring.Summarize(TimeSpan.FromSeconds(5), At(20)).KernelOomKills); // one value only
    }

    [Fact]
    public void Kernel_oom_kills_ignores_null_samples_and_is_null_without_two_values()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(oom: null, at: At(0)), HealthStatus.Ok);
        ring.Add(Make(oom: 4, at: At(1)), HealthStatus.Ok);
        ring.Add(Make(oom: null, at: At(2)), HealthStatus.Ok);
        Assert.Null(ring.Summarize(Hour, At(2)).KernelOomKills);
        ring.Add(Make(oom: 7, at: At(3)), HealthStatus.Ok);
        Assert.Equal(3, ring.Summarize(Hour, At(3)).KernelOomKills);
    }

    [Fact]
    public void Transitions_are_filtered_by_window_and_oldest_first()
    {
        var ring = new PeakRing(10);
        ring.AddTransition(new Transition(At(0), HealthStatus.Ok, HealthStatus.Warn, ["a"]));
        ring.AddTransition(new Transition(At(50), HealthStatus.Warn, HealthStatus.Critical, ["b"]));
        ring.AddTransition(new Transition(At(90), HealthStatus.Critical, HealthStatus.Ok, ["c"]));

        var all = ring.Summarize(Hour, At(100)).Transitions;
        Assert.Equal(["a", "b", "c"], all.Select(t => t.Reasons[0]).ToArray());

        var recent = ring.Summarize(TimeSpan.FromSeconds(60), At(100)).Transitions;
        Assert.Equal(["b", "c"], recent.Select(t => t.Reasons[0]).ToArray());
        Assert.Equal(HealthStatus.Critical, recent[0].To);
    }

    [Fact]
    public void Transition_ring_wraps()
    {
        var ring = new PeakRing(10, transitionCapacity: 2);
        for (var i = 0; i < 5; i++)
            ring.AddTransition(new Transition(At(i), HealthStatus.Ok, HealthStatus.Warn, [$"{i}"]));
        var t = ring.Summarize(Hour, At(5)).Transitions;
        Assert.Equal(["3", "4"], t.Select(x => x.Reasons[0]).ToArray());
    }

    [Theory]
    [InlineData(1, 3600, 3601)]
    [InlineData(5, 3600, 721)]
    [InlineData(10, 3600, 361)]
    [InlineData(60, 3600, 61)]
    [InlineData(600, 3600, 60)]     // clamped up
    [InlineData(0.01, 3600, 20000)] // clamped down
    public void CapacityFor_is_clamped(double intervalSec, double windowSec, int expected) =>
        Assert.Equal(expected, PeakRing.CapacityFor(TimeSpan.FromSeconds(intervalSec), TimeSpan.FromSeconds(windowSec)));

    [Fact]
    public async Task Concurrent_writer_and_readers_do_not_fail()
    {
        var ring = new PeakRing(50);
        using var cts = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested) ring.Summarize(Hour, At(1000));
        }, TestContext.Current.CancellationToken)).ToArray();
        for (var i = 0; i < 5000; i++)
        {
            ring.Add(Make(at: At(i % 1000)), HealthStatus.Ok);
            if (i % 100 == 0) ring.AddTransition(new Transition(At(i % 1000), HealthStatus.Ok, HealthStatus.Warn, []));
        }
        cts.Cancel();
        await Task.WhenAll(readers);
        Assert.Equal(50, ring.Summarize(Hour, At(1000)).SampleCount);
    }

    [Fact]
    public void Io_and_disk_extremes_are_aggregated_with_the_mount_of_the_minimum()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(ioFull: 2, disks: [Disk("/a", 40), Disk("/b", 30)], at: At(0)), HealthStatus.Ok);
        ring.Add(Make(ioFull: 14, disks: [Disk("/a", 35), Disk("/b", 50)], at: At(1)), HealthStatus.Warn);
        ring.Add(Make(ioFull: 5, disks: [Disk("/a", 20, visible: true), Disk("/hidden", null, null, visible: false),
            Disk("/err", 1, 1, error: "EIO")], at: At(2)), HealthStatus.Ok);

        var s = ring.Summarize(Hour, At(2));
        Assert.Equal(14, s.MaxPsiIoFullAvg10);
        Assert.Equal(20, s.MinDiskAvailablePct);
        Assert.Equal("/a", s.MinDiskMount);
    }

    [Fact]
    public void Docker_data_minimum_is_separate_from_the_overall_minimum()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(disks: [Disk("/boot", 5), Disk("/var/lib/docker", 40, docker: true)], at: At(0)), HealthStatus.Ok);
        ring.Add(Make(disks: [Disk("/boot", 6), Disk("/var/lib/docker", 25, docker: true)], at: At(1)), HealthStatus.Ok);
        ring.Add(Make(disks: [Disk("/boot", 9), Disk("/var/lib/docker", 30, docker: true)], at: At(2)), HealthStatus.Ok);

        var s = ring.Summarize(Hour, At(2));
        Assert.Equal(25, s.MinDockerDataAvailablePct);
        Assert.Equal(5, s.MinDiskAvailablePct);
        Assert.Equal("/boot", s.MinDiskMount);
    }

    [Fact]
    public void Docker_data_minimum_is_null_without_a_docker_mount()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(disks: [Disk("/a", 40)], at: At(0)), HealthStatus.Ok);
        Assert.Null(ring.Summarize(Hour, At(0)).MinDockerDataAvailablePct);
    }

    [Fact]
    public void Io_and_disk_are_null_without_data()
    {
        var ring = new PeakRing(10);
        ring.Add(Make(at: At(0)), HealthStatus.Ok);
        var s = ring.Summarize(Hour, At(0));
        Assert.Null(s.MaxPsiIoFullAvg10);
        Assert.Null(s.MinDiskAvailablePct);
        Assert.Null(s.MinDiskMount);
    }

    [Fact]
    public void Tracks_the_maximum_cpu_some_avg10()
    {
        var ring = new PeakRing(10);
        Assert.Null(ring.Summarize(Hour, At(0)).MaxPsiCpuSomeAvg10);
        ring.Add(Make(at: At(0)), HealthStatus.Ok);
        Assert.Null(ring.Summarize(Hour, At(0)).MaxPsiCpuSomeAvg10);
        ring.Add(Make(cpuSome10: 20, at: At(1)), HealthStatus.Ok);
        ring.Add(Make(cpuSome10: 84, at: At(2)), HealthStatus.Ok);
        ring.Add(Make(cpuSome10: 30, at: At(3)), HealthStatus.Ok);
        Assert.Equal(84, ring.Summarize(Hour, At(3)).MaxPsiCpuSomeAvg10);
    }
}
