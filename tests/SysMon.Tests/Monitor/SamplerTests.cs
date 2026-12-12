using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Tests.Metrics;
using static SysMon.Tests.Monitor.SampleBuilder;

namespace SysMon.Tests.Monitor;

public sealed class SamplerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-sampler-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(T0);
    private readonly FakeFsStats _stats = new(_ => new FsStat(4096, 1000, 250, 5000, 4000));

    public SamplerTests()
    {
        var fixtures = Path.Combine(Fixture.Dir, "root");
        Directory.CreateDirectory(Path.Combine(_root, "proc", "1"));
        Directory.CreateDirectory(Path.Combine(_root, "proc", "pressure"));
        File.Copy(Path.Combine(fixtures, "proc", "meminfo"), Path.Combine(_root, "proc", "meminfo"));
        File.Copy(Path.Combine(fixtures, "proc", "1", "mountinfo"), Path.Combine(_root, "proc", "1", "mountinfo"));
        File.Copy(Path.Combine(Fixture.Dir, "psi-io.txt"), Path.Combine(_root, "proc", "pressure", "io"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Sampler Make(TimeSpan? refresh = null) =>
        new(new MetricsReader(new ProcFs(_root), _stats), _time, refresh);

    private Sampler MakeWith(DiskExclusion exclusion) =>
        new(new MetricsReader(new ProcFs(_root), new FakeFsStats(p => p == "/oem" ? new FsStat(4096, 1000, 10, 5000, 4000) : new FsStat(4096, 1000, 250, 5000, 4000)), exclusion), _time);

    [Fact]
    public void An_excluded_tiny_mount_changes_neither_status_nor_peaks()
    {
        var sample = MakeWith(DiskExclusion.Default).Take(freshDisks: true);
        Assert.DoesNotContain(sample.Disks, d => d.MountPoint == "/oem");
        // The fixture's IO PSI is high, so the status itself is not ok; only the disk rule must stay silent.
        var assessment = HealthAssessor.Assess(sample, Thresholds.Default, false);
        Assert.DoesNotContain(assessment.Reasons, r => r.StartsWith("disk ", StringComparison.Ordinal));
        Assert.Equal(HealthStatus.Ok, HealthAssessor.Assess(SampleBuilder.Make(disks: sample.Disks), Thresholds.Default, false).Status);
        var ring = new PeakRing(10);
        ring.Add(sample, HealthStatus.Ok);
        var peaks = ring.Summarize(TimeSpan.FromMinutes(5), sample.At);
        Assert.Equal(25, peaks.MinDiskAvailablePct);
        Assert.NotEqual("/oem", peaks.MinDiskMount);
    }

    [Fact]
    public void Without_an_exclusion_the_tiny_mount_is_critical_and_the_minimum()
    {
        var sample = MakeWith(DiskExclusion.None).Take(freshDisks: true);
        var assessment = HealthAssessor.Assess(sample, Thresholds.Default, false);
        Assert.Equal(HealthStatus.Critical, HealthAssessor.Assess(SampleBuilder.Make(disks: sample.Disks), Thresholds.Default, false).Status);
        Assert.Contains(assessment.Reasons, r => r.StartsWith("disk /oem available 1.0%", StringComparison.Ordinal));
        var ring = new PeakRing(10);
        ring.Add(sample, HealthStatus.Ok);
        Assert.Equal("/oem", ring.Summarize(TimeSpan.FromMinutes(5), sample.At).MinDiskMount);
    }

    [Fact]
    public void Take_reads_io_pressure_every_time()
    {
        var s = Make().Take();
        Assert.Equal(87.52, s.IoPressure!.Full!.Avg10);
        File.WriteAllText(Path.Combine(_root, "proc", "pressure", "io"),
            "some avg10=1.00 avg60=0.00 avg300=0.00 total=1\nfull avg10=2.00 avg60=0.00 avg300=0.00 total=1\n");
        Assert.Equal(2.0, Make().Take().IoPressure!.Full!.Avg10);
    }

    [Fact]
    public void Missing_io_pressure_is_null()
    {
        File.Delete(Path.Combine(_root, "proc", "pressure", "io"));
        Assert.Null(Make().Take().IoPressure);
    }

    [Fact]
    public void Disks_are_cached_until_the_period_has_passed()
    {
        var sampler = Make();
        var first = sampler.Take();
        Assert.NotEmpty(first.Disks);
        var calls = _stats.Calls.Count;
        Assert.True(calls > 0);

        _time.Advance(TimeSpan.FromSeconds(9));
        var second = sampler.Take();
        Assert.Equal(calls, _stats.Calls.Count);
        Assert.Same(first.Disks, second.Disks);

        _time.Advance(TimeSpan.FromSeconds(1));
        var third = sampler.Take();
        Assert.Equal(calls * 2, _stats.Calls.Count);
        Assert.NotSame(first.Disks, third.Disks);
    }

    [Fact]
    public void The_refresh_period_is_a_constructor_parameter()
    {
        var sampler = Make(TimeSpan.FromSeconds(2));
        sampler.Take();
        var calls = _stats.Calls.Count;
        _time.Advance(TimeSpan.FromSeconds(1));
        sampler.Take();
        Assert.Equal(calls, _stats.Calls.Count);
        _time.Advance(TimeSpan.FromSeconds(1));
        sampler.Take();
        Assert.Equal(calls * 2, _stats.Calls.Count);
    }

    [Fact]
    public void Fresh_disks_bypass_the_cache_and_renew_it()
    {
        var sampler = Make();
        var first = sampler.Take();
        var calls = _stats.Calls.Count;

        var forced = sampler.Take(freshDisks: true);
        Assert.Equal(calls * 2, _stats.Calls.Count);
        Assert.NotSame(first.Disks, forced.Disks);

        // The forced read restarted the period.
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Same(forced.Disks, sampler.Take().Disks);
        Assert.Equal(calls * 2, _stats.Calls.Count);
    }
}
