using System.Text.Json;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Tools;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Metrics;

public class ContainerRateTrackerTests
{
    private static readonly DateTimeOffset T0 = SampleBuilder.T0;

    internal static ContainerUsage U(string id, long mem = 100, long? cpu = 0, long? rd = 0, long? wr = 0, string kind = "container") =>
        new(id, kind, "docker", "/" + id, mem, null, null, null, null, null, null, cpu, rd, wr, null, null, null, null);

    [Fact]
    public void Computes_cpu_and_io_rates_from_the_last_two_observations()
    {
        var t = new ContainerRateTracker();
        Assert.Empty(t.Observe(T0, [U("a", cpu: 1_000_000, rd: 0, wr: 0)]));
        var rates = t.Observe(T0.AddSeconds(2), [U("a", cpu: 3_000_000, rd: 4 * 1024 * 1024, wr: 1024 * 1024)]);
        Assert.Equal(100, rates["a"].CpuPct!.Value, 6);
        Assert.Equal(2, rates["a"].ReadMibPerSec!.Value, 6);
        Assert.Equal(0.5, rates["a"].WriteMibPerSec!.Value, 6);
    }

    [Fact]
    public void A_counter_that_went_backwards_gives_null_for_that_rate_only()
    {
        var t = new ContainerRateTracker();
        t.Observe(T0, [U("a", cpu: 5_000_000, rd: 100, wr: 0)]);
        var r = t.Observe(T0.AddSeconds(1), [U("a", cpu: 1_000, rd: 100 + 1024 * 1024, wr: 0)])["a"];
        Assert.Null(r.CpuPct);
        Assert.Equal(1, r.ReadMibPerSec!.Value, 6);
        Assert.Equal(0, r.WriteMibPerSec);
    }

    [Fact]
    public void Missing_counters_give_null_rates()
    {
        var t = new ContainerRateTracker();
        t.Observe(T0, [U("a", cpu: null, rd: null)]);
        var r = t.Observe(T0.AddSeconds(1), [U("a", cpu: 10, rd: 10)])["a"];
        Assert.Null(r.CpuPct);
        Assert.Null(r.ReadMibPerSec);
    }

    [Fact]
    public void Vanished_ids_are_dropped_and_new_ones_have_no_rate_yet()
    {
        var t = new ContainerRateTracker();
        t.Observe(T0, [U("a"), U("b")]);
        var rates = t.Observe(T0.AddSeconds(1), [U("b"), U("c")]);
        Assert.Equal(["b"], rates.Keys);
        Assert.Equal(2, t.TrackedCount);
        var next = t.Observe(T0.AddSeconds(2), [U("c")]);
        Assert.Equal(["c"], next.Keys);
        Assert.Equal(1, t.TrackedCount);
    }

    [Fact]
    public void Tracks_at_most_the_cap_keeping_the_biggest_memory()
    {
        var t = new ContainerRateTracker();
        var rows = Enumerable.Range(0, 70).Select(i => U($"c{i:D2}", mem: 1000 + i)).ToList();
        t.Observe(T0, rows);
        Assert.Equal(ContainerRateTracker.MaxTracked, t.TrackedCount);
        var rates = t.Observe(T0.AddSeconds(1), rows);
        Assert.Equal(64, rates.Count);
        Assert.DoesNotContain("c00", rates.Keys); // the smallest were left out
        Assert.Contains("c69", rates.Keys);
    }

    [Fact]
    public void Latest_needs_two_observations_and_goes_stale()
    {
        var t = new ContainerRateTracker();
        var age = TimeSpan.FromSeconds(3);
        Assert.Null(t.Latest(T0, age));
        t.Observe(T0, [U("a")]);
        Assert.Null(t.Latest(T0, age)); // a single observation has no rates
        t.Observe(T0.AddSeconds(1), [U("a")]);
        var latest = t.Latest(T0.AddSeconds(3), age);
        Assert.NotNull(latest);
        Assert.Equal("monitor", latest.Source);
        Assert.Equal(1000, latest.WindowMs);
        Assert.Null(t.Latest(T0.AddSeconds(5), age));
        Assert.Null(t.Latest(T0, age)); // clock went backwards
    }
}

/// <summary>The containers tool over a temporary cgroup tree whose counters the tests change between reads.</summary>
public sealed class ContainersRateToolTests : IDisposable
{
    private static readonly string A = new('a', 64);
    private static readonly string B = new('b', 64);
    private static readonly string C = new('c', 64);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-rates-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(SampleBuilder.T0);
    private readonly MetricsReader _reader;

    public ContainersRateToolTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "proc"));
        File.WriteAllText(Path.Combine(_root, "proc/meminfo"), "MemTotal: 1000000 kB\nMemAvailable: 500000 kB\n");
        File.WriteAllText(Path.Combine(_root, "sys/fs/cgroup/cgroup.controllers".Replace('/', Path.DirectorySeparatorChar)).Prepare(), "memory\n");
        Set(A, mem: 300 * Mib, cpuUsec: 0, rd: 0, wr: 0);
        Set(B, mem: 200 * Mib, cpuUsec: 0, rd: 0, wr: 0);
        Set(C, mem: 100 * Mib, cpuUsec: 0, rd: 0, wr: 0);
        _reader = new MetricsReader(new ProcFs(_root));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private const long Mib = 1024 * 1024;

    private void Set(string id, long? mem = null, long? cpuUsec = null, long? rd = null, long? wr = null)
    {
        var dir = Path.Combine(_root, "sys/fs/cgroup/system.slice", $"docker-{id}.scope").Prepare();
        Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
        Directory.CreateDirectory(dir);
        if (mem is { } m) File.WriteAllText(Path.Combine(dir, "memory.current"), m + "\n");
        if (cpuUsec is { } c) File.WriteAllText(Path.Combine(dir, "cpu.stat"), $"usage_usec {c}\n");
        if (rd is not null && wr is not null) File.WriteAllText(Path.Combine(dir, "io.stat"), $"8:0 rbytes={rd} wbytes={wr}\n");
    }

    private const string BuildId = "trq5zxs3kpcbxshcy6ksa5n3m";

    private string BuildDir => Path.Combine(_root, "sys/fs/cgroup/system.slice", "system.slice:docker:" + BuildId);

    private void SetBuild(long cpuUsec)
    {
        Directory.CreateDirectory(BuildDir);
        File.WriteAllText(Path.Combine(BuildDir, "memory.current"), 400 * Mib + "\n");
        File.WriteAllText(Path.Combine(BuildDir, "cpu.stat"), $"usage_usec {cpuUsec}\n");
        File.WriteAllText(Path.Combine(BuildDir, "io.stat"), "");
    }

    // Over one 500 ms sample: A uses 0.25 core and reads 1 MiB, B uses 0.5 core and writes 2 MiB, C is idle.
    private long _bursts;

    private void Burn500ms()
    {
        _bursts++;
        Set(A, cpuUsec: 125_000 * _bursts, rd: Mib * _bursts, wr: 0);
        Set(B, cpuUsec: 250_000 * _bursts, rd: 0, wr: 2 * Mib * _bursts);
    }

    private ContainersTool Tool(ContainerWatcher? w = null, Action<TimeSpan>? sleep = null) =>
        new(_reader, w, _time, sleep ?? (d => { Burn500ms(); _time.Advance(d); }));

    private static JsonElement Run(ContainersTool tool, string? args = null)
    {
        // Every field: these tests are about the rates.
        using var doc = JsonDocument.Parse(args is null ? "{\"detail\":true}" : "{\"detail\":true," + args[1..]);
        var ok = Assert.IsType<ToolOk>(tool.Run(doc.RootElement.Clone()));
        using var result = JsonDocument.Parse(JsonOut.Write(ok.Write));
        return result.RootElement.Clone();
    }

    private static string[] Ids(JsonElement p) =>
        p.GetProperty("containers").EnumerateArray().Select(r => r.GetProperty("id").GetString()!).ToArray();

    [Fact]
    public void Without_a_monitor_two_reads_500_ms_apart_give_the_rates()
    {
        var p = Run(Tool());
        Assert.Equal("sampled", p.GetProperty("rate_source").GetString());
        Assert.Equal(500, p.GetProperty("rate_window_ms").GetInt32());
        var rows = p.GetProperty("containers").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        Assert.Equal(25.0, rows["aaaaaaaaaaaa"].GetProperty("cpu_pct").GetDouble());
        Assert.Equal(2.0, rows["aaaaaaaaaaaa"].GetProperty("io_read_mib_s").GetDouble());
        Assert.Equal(0.0, rows["aaaaaaaaaaaa"].GetProperty("io_write_mib_s").GetDouble());
        Assert.Equal(50.0, rows["bbbbbbbbbbbb"].GetProperty("cpu_pct").GetDouble());
        Assert.Equal(4.0, rows["bbbbbbbbbbbb"].GetProperty("io_write_mib_s").GetDouble());
    }

    [Fact]
    public void The_sampled_window_is_the_measured_one()
    {
        var p = Run(Tool(sleep: d => { Burn500ms(); _time.Advance(d * 2); }));
        Assert.Equal(1000, p.GetProperty("rate_window_ms").GetInt32());
        Assert.Equal(12.5, p.GetProperty("containers").EnumerateArray()
            .First(r => r.GetProperty("id").GetString() == "aaaaaaaaaaaa").GetProperty("cpu_pct").GetDouble());
    }

    [Fact]
    public void A_fresh_monitor_is_used_without_sleeping()
    {
        var watcher = new ContainerWatcher(_reader, TimeSpan.FromSeconds(1), new ContainerPeaks());
        watcher.Observe(_time.GetUtcNow());
        _time.Advance(TimeSpan.FromSeconds(1));
        Set(A, cpuUsec: 500_000, rd: 3 * Mib, wr: 0);
        Set(B, cpuUsec: 0, rd: 0, wr: 0);
        Set(C, cpuUsec: 0, rd: 0, wr: 0);
        watcher.Observe(_time.GetUtcNow());

        var p = Run(Tool(watcher, _ => throw new InvalidOperationException("must not sample")));
        Assert.Equal("monitor", p.GetProperty("rate_source").GetString());
        Assert.Equal(1000, p.GetProperty("rate_window_ms").GetInt32());
        var a = p.GetProperty("containers")[0];
        Assert.Equal("aaaaaaaaaaaa", a.GetProperty("id").GetString());
        Assert.Equal(50.0, a.GetProperty("cpu_pct").GetDouble());
        Assert.Equal(3.0, a.GetProperty("io_read_mib_s").GetDouble());
    }

    [Fact]
    public void A_build_row_gets_rates_samples_on_first_sight_and_vanishes_cleanly()
    {
        var peaks = new ContainerPeaks();
        var watcher = new ContainerWatcher(_reader, TimeSpan.FromSeconds(1), peaks);
        watcher.Observe(_time.GetUtcNow());
        _time.Advance(TimeSpan.FromSeconds(1));
        watcher.Observe(_time.GetUtcNow());

        SetBuild(0); // appears after the last observation: the monitor does not know it
        var burn = 0L;
        void Sleep(TimeSpan d) { burn += 750_000; SetBuild(burn); _time.Advance(d); }
        var p = Run(Tool(watcher, Sleep));
        Assert.Equal("sampled", p.GetProperty("rate_source").GetString());
        var row = p.GetProperty("containers").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "build");
        Assert.Equal("build:" + BuildId, row.GetProperty("id").GetString());
        Assert.Equal("docker", row.GetProperty("runtime").GetString());
        Assert.Equal(150.0, row.GetProperty("cpu_pct").GetDouble(), 6);
        Assert.Equal(0.0, row.GetProperty("io_read_mib_s").GetDouble());
        Assert.Equal(0.0, row.GetProperty("io_write_mib_s").GetDouble());
        Assert.Equal("build:" + BuildId, Ids(Run(Tool(watcher, Sleep), "{\"sort\":\"cpu\"}"))[0]);

        // the monitor sees it for two ticks (peaks record it), then it is gone: the monitor data stays usable
        _time.Advance(TimeSpan.FromSeconds(1));
        watcher.Observe(_time.GetUtcNow());
        _time.Advance(TimeSpan.FromSeconds(1));
        watcher.Observe(_time.GetUtcNow());
        Assert.Equal("monitor", Run(Tool(watcher, _ => throw new InvalidOperationException())).GetProperty("rate_source").GetString());
        Directory.Delete(BuildDir, recursive: true);
        _time.Advance(TimeSpan.FromSeconds(1));
        watcher.Observe(_time.GetUtcNow());
        var after = Run(Tool(watcher, _ => throw new InvalidOperationException()));
        Assert.Equal("monitor", after.GetProperty("rate_source").GetString());
        Assert.DoesNotContain("build:" + BuildId, Ids(after));

        var peak = peaks.Summarize(TimeSpan.FromMinutes(1), _time.GetUtcNow(), 10).Single(r => r.Kind == "build");
        Assert.Equal("build:" + BuildId, peak.Id);
        Assert.Equal("docker", peak.Runtime);
        Assert.Equal(400 * Mib, peak.MemoryPeakBytes);
    }

    [Fact]
    public void Stale_monitor_data_or_an_unknown_container_falls_back_to_sampling()
    {
        var watcher = new ContainerWatcher(_reader, TimeSpan.FromSeconds(1), new ContainerPeaks());
        watcher.Observe(_time.GetUtcNow());
        _time.Advance(TimeSpan.FromSeconds(1));
        watcher.Observe(_time.GetUtcNow());

        _time.Advance(TimeSpan.FromSeconds(10)); // stale: older than three intervals
        Assert.Equal("sampled", Run(Tool(watcher)).GetProperty("rate_source").GetString());

        watcher.Observe(_time.GetUtcNow());
        _time.Advance(TimeSpan.FromSeconds(1));
        watcher.Observe(_time.GetUtcNow());
        Assert.Equal("monitor", Run(Tool(watcher, _ => throw new InvalidOperationException())).GetProperty("rate_source").GetString());

        Set(new string('d', 64), mem: Mib, cpuUsec: 0, rd: 0, wr: 0); // appeared after the last observation
        Assert.Equal("sampled", Run(Tool(watcher)).GetProperty("rate_source").GetString());
    }

    [Fact]
    public void The_watcher_reads_at_most_about_once_per_second()
    {
        var tracker = new ContainerWatcher(_reader, TimeSpan.FromMilliseconds(200), new ContainerPeaks());
        tracker.Observe(_time.GetUtcNow());
        _time.Advance(TimeSpan.FromMilliseconds(200));
        tracker.Observe(_time.GetUtcNow()); // skipped
        Assert.Null(tracker.Tracker.Latest(_time.GetUtcNow(), TimeSpan.FromMinutes(1)));
        _time.Advance(TimeSpan.FromMilliseconds(800));
        tracker.Observe(_time.GetUtcNow());
        Assert.NotNull(tracker.Tracker.Latest(_time.GetUtcNow(), TimeSpan.FromMinutes(1)));
        Assert.Equal(TimeSpan.FromSeconds(3), tracker.FreshFor);
    }

    [Fact]
    public void Sort_orders_by_memory_cpu_or_io_with_ties_by_id()
    {
        Assert.Equal(["aaaaaaaaaaaa", "bbbbbbbbbbbb", "cccccccccccc"], Ids(Run(Tool())));
        Assert.Equal(["aaaaaaaaaaaa", "bbbbbbbbbbbb", "cccccccccccc"], Ids(Run(Tool(), "{\"sort\":\"memory\"}")));
        Assert.Equal(["bbbbbbbbbbbb", "aaaaaaaaaaaa", "cccccccccccc"], Ids(Run(Tool(), "{\"sort\":\"cpu\"}")));
        Assert.Equal(["bbbbbbbbbbbb", "aaaaaaaaaaaa", "cccccccccccc"], Ids(Run(Tool(), "{\"sort\":\"io\",\"limit\":3}"))); // B 4 > A 2 > C 0
        Assert.Equal(["bbbbbbbbbbbb"], Ids(Run(Tool(), "{\"sort\":\"cpu\",\"limit\":1}")));
    }

    [Fact]
    public void Rows_without_a_rate_sort_last()
    {
        // A container that appears during the sample window has no rate and goes behind the idle one in sort=cpu.
        var d = new string('d', 64);
        var p = Run(Tool(sleep: x => { Burn500ms(); Set(d, mem: 900 * Mib, cpuUsec: 5, rd: 0, wr: 0); _time.Advance(x); }), "{\"sort\":\"cpu\"}");
        Assert.Equal("dddddddddddd", Ids(p)[^1]);
        var last = p.GetProperty("containers").EnumerateArray().Last();
        Assert.Equal(JsonValueKind.Null, last.GetProperty("cpu_pct").ValueKind);
        Assert.Equal(JsonValueKind.Null, last.GetProperty("io_read_mib_s").ValueKind);
    }

    [Theory]
    [InlineData("{\"sort\":\"name\"}")]
    [InlineData("{\"sort\":3}")]
    [InlineData("{\"sort\":true}")]
    public void Invalid_sort_is_an_error_naming_the_argument(string args)
    {
        using var doc = JsonDocument.Parse(args);
        var err = Assert.IsType<ToolError>(Tool().Run(doc.RootElement));
        Assert.Contains("'sort'", err.Message, StringComparison.Ordinal);
        Assert.Contains("memory, cpu, io", err.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_null_sort_means_memory()
    {
        Assert.Equal("aaaaaaaaaaaa", Ids(Run(Tool(), "{\"sort\":null}"))[0]);
    }
}

internal static class PathExtensions
{
    /// <summary>Creates the parent directory and returns the path (test helper).</summary>
    public static string Prepare(this string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
}

public class ContainerPeaksTests
{
    [Fact]
    public void Containers_with_different_loads_keep_separate_maxima_including_io()
    {
        var p = new ContainerPeaks();
        p.Record(T0, "a", "container", "docker", 4 * 1024 * 1024, 168.6, 3.0);
        p.Record(T0.AddSeconds(20), "a", "container", "docker", 3 * 1024 * 1024, 20, 12.5);
        p.Record(T0, "b", "container", "docker", 9 * 1024 * 1024, 5.0, null);
        p.Record(T0.AddSeconds(20), "b", "container", "docker", 8 * 1024 * 1024, 7.5, null);
        var rows = p.Summarize(TimeSpan.FromMinutes(5), T0.AddSeconds(30), 10).ToDictionary(r => r.Id);
        Assert.Equal(168.6, rows["a"].CpuPctMax);
        Assert.Equal(4 * 1024 * 1024, rows["a"].MemoryPeakBytes);
        Assert.Equal(12.5, rows["a"].IoMibPerSecMax);
        Assert.Equal(7.5, rows["b"].CpuPctMax);
        Assert.Equal(9 * 1024 * 1024, rows["b"].MemoryPeakBytes);
        Assert.Null(rows["b"].IoMibPerSecMax); // no rate was ever known: null, not 0
    }

    [Fact]
    public void Peaks_payload_writes_io_mib_s_max_as_a_number_or_null()
    {
        var ring = new PeakRing(10);
        ring.Containers.Record(T0, "a", "container", "docker", 1024, 1, 36.0);
        ring.Containers.Record(T0, "b", "container", "docker", 512, 1, null);
        ring.Add(SampleBuilder.Make(at: T0), HealthStatus.Ok);
        var s = ring.Summarize(TimeSpan.FromMinutes(5), T0);
        using var d = JsonDocument.Parse(JsonOut.Write(w => SysMon.Protocol.Payloads.PeaksPayload.Write(w, s)));
        var rows = d.RootElement.GetProperty("containers").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        Assert.Equal(36.0, rows["a"].GetProperty("io_mib_s_max").GetDouble());
        Assert.Equal(JsonValueKind.Null, rows["b"].GetProperty("io_mib_s_max").ValueKind);
    }

    [Fact]
    public void Watcher_records_read_plus_write_as_the_io_peak()
    {
        var root = Path.Combine(Path.GetTempPath(), "sysmon-io-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "sys/fs/cgroup/system.slice", "docker-" + new string('a', 64) + ".scope");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(root, "sys/fs/cgroup/cgroup.controllers"), "cpu memory io\n");
            File.WriteAllText(Path.Combine(dir, "memory.current"), "1048576\n");
            void Io(long rd, long wr) => File.WriteAllText(Path.Combine(dir, "io.stat"), $"259:0 rbytes={rd} wbytes={wr}\n");
            var peaks = new ContainerPeaks();
            var watcher = new ContainerWatcher(new MetricsReader(new ProcFs(root)), TimeSpan.FromSeconds(1), peaks);
            Io(0, 0);
            watcher.Observe(T0);
            Io(1024 * 1024, 3 * 1024 * 1024);
            watcher.Observe(T0.AddSeconds(1));
            var row = Assert.Single(peaks.Summarize(TimeSpan.FromMinutes(1), T0.AddSeconds(2), 10));
            Assert.Equal(4.0, row.IoMibPerSecMax);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_missing_rate_is_null_in_the_containers_payload_never_zero()
    {
        var usage = ContainerRateTrackerTests.U("a", rd: 5, wr: 5);
        var snapshot = new ContainerSnapshot(2, [usage], null);
        var rates = new ContainerRates("sampled", 500, new Dictionary<string, ContainerRate>
        {
            ["a"] = new(null, null, 2.5),
        });
        foreach (var r in new[] { ContainerRates.None, rates })
        {
            using var d = JsonDocument.Parse(JsonOut.Write(w => SysMon.Protocol.Payloads.ContainersPayload.Write(w, snapshot, 10, "io", r)));
            var row = d.RootElement.GetProperty("containers")[0];
            Assert.Equal(JsonValueKind.Null, row.GetProperty("cpu_pct").ValueKind);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("io_read_mib_s").ValueKind);
            if (ReferenceEquals(r, rates)) Assert.Equal(2.5, row.GetProperty("io_write_mib_s").GetDouble());
            else Assert.Equal(JsonValueKind.Null, row.GetProperty("io_write_mib_s").ValueKind);
        }
    }

    [Fact]
    public void Small_io_rates_are_not_rounded_to_zero_and_io_stat_sums_all_devices()
    {
        var content = "8:0 rbytes=4096 wbytes=113246208 rios=1 wios=216 dbytes=0 dios=0\n"
            + "259:0 rbytes=1048576 wbytes=2097152 rios=1 wios=1 dbytes=0 dios=0\n"
            + "253:0 rbytes=0 wbytes=1048576 rios=0 wios=1 dbytes=0 dios=0\n";
        var (rd, wr) = CgroupFileParser.IoBytes(content);
        Assert.Equal(4096 + 1048576, rd);
        Assert.Equal(113246208 + 2097152 + 1048576, wr);

        var rate = ContainerRate.Between(
            ContainerRateTrackerTests.U("a", rd: 0, wr: 0), ContainerRateTrackerTests.U("a", rd: 0, wr: 100 * 1024), TimeSpan.FromSeconds(1))!;
        using var d = JsonDocument.Parse(JsonOut.Write(w => SysMon.Protocol.Payloads.ContainersPayload.Write(
            w, new ContainerSnapshot(2, [ContainerRateTrackerTests.U("a")], null), 10, "memory",
            new ContainerRates("monitor", 1000, new Dictionary<string, ContainerRate> { ["a"] = rate }))));
        Assert.Equal(0.1, d.RootElement.GetProperty("containers")[0].GetProperty("io_write_mib_s").GetDouble());
    }

    [Theory]
    [InlineData(100L, 10L, 300L, 40L, 15.0)]   // 30 of 200 new periods throttled
    [InlineData(100L, 10L, 100L, 10L, null)]   // no period elapsed
    [InlineData(100L, 10L, 200L, 210L, 100.0)] // never above 100
    [InlineData(100L, 10L, 50L, 5L, null)]     // counters went backwards
    public void Throttled_pct_is_the_share_of_new_periods_that_were_throttled(long p0, long t0, long p1, long t1, double? expected)
    {
        var rate = ContainerRate.Between(
            ContainerRateTrackerTests.U("a") with { CpuNrPeriods = p0, CpuNrThrottled = t0 },
            ContainerRateTrackerTests.U("a") with { CpuNrPeriods = p1, CpuNrThrottled = t1 }, TimeSpan.FromSeconds(2))!;
        Assert.Equal(expected, rate.CpuThrottledPct);
    }

    [Fact]
    public void Throttled_pct_is_null_when_a_counter_is_unknown_and_reaches_the_payload()
    {
        var known = ContainerRateTrackerTests.U("a") with { CpuNrPeriods = 0, CpuNrThrottled = 0, CpuMaxCores = 1.5, CpuThrottledUsec = 2_500_000 };
        Assert.Null(ContainerRate.Between(ContainerRateTrackerTests.U("a"), known, TimeSpan.FromSeconds(1))!.CpuThrottledPct);
        var after = known with { CpuNrPeriods = 20, CpuNrThrottled = 5, CpuThrottledUsec = 3_000_000 };
        var rate = ContainerRate.Between(known, after, TimeSpan.FromSeconds(2))!;
        using var d = JsonDocument.Parse(JsonOut.Write(w => SysMon.Protocol.Payloads.ContainersPayload.Write(
            w, new ContainerSnapshot(2, [after, ContainerRateTrackerTests.U("b")], null), 10, "memory",
            new ContainerRates("monitor", 2000, new Dictionary<string, ContainerRate> { ["a"] = rate }))));
        var rows = d.RootElement.GetProperty("containers").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        Assert.Equal((25.0, 1.5, 5, 3.0), (rows["a"].GetProperty("cpu_throttled_pct").GetDouble(), rows["a"].GetProperty("cpu_max_cores").GetDouble(),
            rows["a"].GetProperty("cpu_nr_throttled").GetInt32(), rows["a"].GetProperty("cpu_throttled_s").GetDouble()));
        foreach (var k in new[] { "cpu_throttled_pct", "cpu_max_cores", "cpu_nr_throttled", "cpu_throttled_s" })
            Assert.Equal(JsonValueKind.Null, rows["b"].GetProperty(k).ValueKind);
    }

    private static readonly DateTimeOffset T0 = SampleBuilder.T0;

    [Fact]
    public void Keeps_the_maxima_per_id_sorted_by_memory_peak()
    {
        var p = new ContainerPeaks();
        p.Record(T0, "a", "container", "docker", 100, 10);
        p.Record(T0.AddSeconds(30), "a", "container", "docker", 300, 5);
        p.Record(T0.AddSeconds(40), "a", "container", "docker", 200, 80);
        p.Record(T0.AddSeconds(40), "b", "daemon", "docker", 900, null);
        var rows = p.Summarize(TimeSpan.FromMinutes(5), T0.AddSeconds(60), 10);
        Assert.Equal(["b", "a"], rows.Select(r => r.Id));
        Assert.Equal(900, rows[0].MemoryPeakBytes);
        Assert.Null(rows[0].CpuPctMax);
        Assert.Equal("daemon", rows[0].Kind);
        Assert.Equal(300, rows[1].MemoryPeakBytes);
        Assert.Equal(80, rows[1].CpuPctMax);
        Assert.Equal(T0.AddSeconds(40), rows[1].LastSeen);
    }

    private static void Big(ContainerPeaks p, int n, long baseMem = 1000)
    {
        for (var i = 0; i < n; i++) p.Record(T0, $"big{i:00}", "container", "docker", baseMem + i, null);
    }

    [Fact]
    public void An_oom_killed_small_container_is_listed_beyond_top()
    {
        var p = new ContainerPeaks();
        Big(p, 12);
        p.Record(T0, "small", "container", "docker", 200, null);
        p.RecordOomKill(T0.AddSeconds(1), "small", "container", "docker", 200);
        var rows = p.Summarize(TimeSpan.FromMinutes(1), T0.AddSeconds(5), 10);
        Assert.Equal(11, rows.Count);
        var small = Assert.Single(rows, r => r.Id == "small");
        Assert.Equal(1, small.OomKills);
        Assert.Equal(200, small.MemoryPeakBytes);
        Assert.Equal("small", rows[^1].Id); // sorted by memory peak
    }

    [Fact]
    public void Without_oom_rows_the_result_is_the_plain_top()
    {
        var p = new ContainerPeaks();
        Big(p, 15);
        var rows = p.Summarize(TimeSpan.FromMinutes(1), T0, 10);
        Assert.Equal(Enumerable.Range(5, 10).Reverse().Select(i => $"big{i:00}"), rows.Select(r => r.Id));
    }

    [Fact]
    public void An_oom_row_already_in_top_is_not_duplicated()
    {
        var p = new ContainerPeaks();
        Big(p, 12);
        p.RecordOomKill(T0, "big11", "container", "docker", 1011);
        var rows = p.Summarize(TimeSpan.FromMinutes(1), T0, 10);
        Assert.Equal(10, rows.Count);
        Assert.Equal(1, Assert.Single(rows, r => r.Id == "big11").OomKills);
    }

    [Fact]
    public void Oom_extras_are_capped_at_top_most_kills_first()
    {
        var p = new ContainerPeaks();
        Big(p, 3, 1000);
        for (var i = 0; i < 5; i++)
            for (var k = 0; k <= i; k++) p.RecordOomKill(T0, $"oom{i}", "container", "docker", 10 + i);
        var rows = p.Summarize(TimeSpan.FromMinutes(1), T0, 3);
        Assert.Equal(6, rows.Count);
        Assert.Equal(["big02", "big01", "big00", "oom4", "oom3", "oom2"], rows.Select(r => r.Id));
    }

    [Fact]
    public void An_oom_row_older_than_the_window_is_dropped()
    {
        var p = new ContainerPeaks();
        Big(p, 12);
        p.RecordOomKill(T0, "small", "container", "docker", 200);
        var rows = p.Summarize(TimeSpan.FromMinutes(1), T0.AddMinutes(10), 10);
        Assert.DoesNotContain(rows, r => r.Id == "small");
    }

    [Fact]
    public void Top_limits_the_rows()
    {
        var p = new ContainerPeaks();
        for (var i = 0; i < 5; i++) p.Record(T0, $"c{i}", "container", "docker", 100 + i, null);
        Assert.Equal(["c4", "c3"], p.Summarize(TimeSpan.FromMinutes(1), T0, 2).Select(r => r.Id));
    }

    [Fact]
    public void Samples_outside_the_window_expire()
    {
        var p = new ContainerPeaks();
        p.Record(T0, "old", "container", "docker", 1000, 90);
        p.Record(T0.AddMinutes(9), "new", "container", "docker", 10, 1);
        var now = T0.AddMinutes(10);
        Assert.Equal(["old", "new"], p.Summarize(TimeSpan.FromMinutes(15), now, 10).Select(r => r.Id));
        Assert.Equal(["new"], p.Summarize(TimeSpan.FromMinutes(5), now, 10).Select(r => r.Id));
        Assert.Empty(p.Summarize(TimeSpan.FromSeconds(30), now, 10));
    }

    [Fact]
    public void A_reused_bucket_slot_does_not_leak_old_data()
    {
        var p = new ContainerPeaks();
        p.Record(T0, "old", "container", "docker", 1000, null);
        p.Record(T0.AddHours(2), "new", "container", "docker", 1, null); // same ring slot, an hour later
        Assert.Equal(["new"], p.Summarize(TimeSpan.FromHours(1), T0.AddHours(2), 10).Select(r => r.Id));
    }

    [Fact]
    public void A_full_bucket_replaces_the_smallest_only_for_a_bigger_container()
    {
        var p = new ContainerPeaks();
        for (var i = 1; i <= ContainerPeaks.PerBucket; i++) p.Record(T0, $"c{i:D2}", "container", "docker", i * 10, null);
        p.Record(T0, "small", "container", "docker", 5, null);   // smaller than all: dropped
        p.Record(T0, "big", "container", "docker", 1000, null);  // evicts c01
        p.Record(T0, "c02", "container", "docker", 500, null);   // existing ids always update
        var ids = p.Summarize(TimeSpan.FromMinutes(1), T0, 100).Select(r => r.Id).ToList();
        Assert.Equal(ContainerPeaks.PerBucket, ids.Count);
        Assert.DoesNotContain("small", ids);
        Assert.DoesNotContain("c01", ids);
        Assert.Equal(["big", "c02"], ids.Take(2));
    }

    [Fact]
    public void Peak_ring_summary_carries_the_container_rows()
    {
        var ring = new PeakRing(10);
        ring.Containers.Record(T0, "a", "container", "docker", 5 * 1024 * 1024, 12.5);
        ring.Add(SampleBuilder.Make(at: T0), HealthStatus.Ok);
        var s = ring.Summarize(TimeSpan.FromMinutes(5), T0);
        Assert.Equal("a", Assert.Single(s.Containers!).Id);
        var bytes = JsonOut.Write(w => SysMon.Protocol.Payloads.PeaksPayload.Write(w, s));
        using var d = JsonDocument.Parse(bytes);
        var row = d.RootElement.GetProperty("containers")[0];
        Assert.Equal(5.0, row.GetProperty("memory_peak_mib").GetDouble());
        Assert.Equal(12.5, row.GetProperty("cpu_pct_max").GetDouble());
        Assert.Equal("2026-01-01T00:00:00.000Z", row.GetProperty("last_seen").GetString());
    }

    [Fact]
    public void Monitor_ticks_feed_the_peaks_through_the_watcher()
    {
        var root = Path.Combine(Path.GetTempPath(), "sysmon-mp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "sys/fs/cgroup/system.slice", "docker-" + new string('a', 64) + ".scope");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(root, "sys/fs/cgroup/cgroup.controllers"), "memory\n");
            File.WriteAllText(Path.Combine(dir, "memory.current"), (7 * 1024 * 1024) + "\n");
            var time = new ManualTimeProvider(T0);
            var ring = new PeakRing(10);
            var watcher = new ContainerWatcher(new MetricsReader(new ProcFs(root)), TimeSpan.FromSeconds(1), ring.Containers);
            var monitor = new HealthMonitor(() => SampleBuilder.Make(at: time.GetUtcNow()), Thresholds.Default, ring, time, containers: watcher);
            monitor.Tick();
            Assert.Equal(7 * 1024 * 1024, Assert.Single(ring.Summarize(TimeSpan.FromMinutes(1), T0).Containers!).MemoryPeakBytes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
