using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public sealed class MetricsReaderTests : IDisposable
{
    private readonly MetricsReader _reader = new(new ProcFs(Path.Combine(Fixture.Dir, "root")));
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "sysmon-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tmp)) Directory.Delete(_tmp, recursive: true);
    }

    [Fact]
    public void Memory_reads_meminfo() => Assert.NotNull(_reader.Memory());

    [Fact]
    public void Pressure_has_memory_but_null_for_missing_cpu_and_io()
    {
        var p = _reader.Pressure();
        Assert.Null(p.Cpu);
        Assert.Null(p.Io);
        Assert.NotNull(p.Memory);
        Assert.Equal(37.12, p.Memory.Some!.Avg10);
        Assert.Equal(31.05, p.Memory.Full!.Avg10);
    }

    [Fact]
    public void MemoryPressure_reads_only_the_memory_file()
    {
        var p = _reader.MemoryPressure();
        Assert.NotNull(p);
        Assert.Equal(37.12, p.Some!.Avg10);
        Assert.Equal(31.05, p.Full!.Avg10);
    }

    [Fact]
    public void MemoryPressure_is_null_when_the_file_is_missing()
    {
        Directory.CreateDirectory(_tmp);
        Assert.Null(new MetricsReader(new ProcFs(_tmp)).MemoryPressure());
    }

    [Fact]
    public void Zram_discovers_devices_in_order()
    {
        var z = _reader.Zram();
        Assert.Equal(["zram0", "zram1"], z.Select(d => d.Name).ToArray());
        Assert.Equal(16519266304L, z[0].DiskSizeBytes);
        Assert.Equal(1073741824L, z[1].DiskSizeBytes);
        Assert.Equal(5836636160L, z[1].OrigDataBytes);
    }

    [Fact]
    public void Load_reads_loadavg_and_cpu_count()
    {
        var (load, cpus) = _reader.Load();
        Assert.NotNull(load);
        Assert.Equal(Environment.ProcessorCount, cpus);
    }

    [Fact]
    public void OomKillTotal_reads_vmstat() => Assert.Equal(7L, _reader.OomKillTotal());

    [Fact]
    public void TopMemoryProcesses_orders_by_rss_and_skips_kernel_threads_and_vanished_pids()
    {
        var top = _reader.TopMemoryProcesses(10);
        Assert.Equal([101, 102, 104, 1, 103], top.Select(p => p.Pid).ToArray());
        Assert.Equal("java", top[0].Name);
        Assert.Equal(2048000L * 1024, top[0].RssBytes);
    }

    [Fact]
    public void TopMemoryProcesses_reports_cgroup_and_container()
    {
        var top = _reader.TopMemoryProcesses(10).ToDictionary(p => p.Pid);
        Assert.Equal("3f4a9c1b7e2d", top[101].ContainerId);
        Assert.StartsWith("/system.slice/docker-", top[101].Cgroup, StringComparison.Ordinal);
        Assert.Equal("9a8b7c6d5e4f", top[104].ContainerId);
        Assert.Equal("/system.slice/ssh.service", top[103].Cgroup);
        Assert.Null(top[103].ContainerId);
    }

    [Fact]
    public void TopMemoryProcesses_gives_a_build_step_process_the_build_id()
    {
        var dir = Path.Combine(_tmp, "proc", "105");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "status"), "Name:\tbuildkit-runc\nPid:\t105\nVmRSS:\t4096 kB\n");
        File.WriteAllText(Path.Combine(dir, "cgroup"), "0::/system.slice/system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m\n");
        var p = Assert.Single(new MetricsReader(new ProcFs(_tmp)).TopMemoryProcesses(10));
        Assert.Equal("/system.slice/system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m", p.Cgroup);
        Assert.Equal("build:trq5zxs3kpcbxshcy6ksa5n3m", p.ContainerId);
    }

    [Fact]
    public void TopMemoryProcesses_tolerates_missing_cgroup_file()
    {
        var p = Assert.Single(_reader.TopMemoryProcesses(10), x => x.Pid == 102);
        Assert.Null(p.Cgroup);
        Assert.Null(p.ContainerId);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(1000, 5)]
    public void TopMemoryProcesses_clamps_n_to_available(int n, int expected) =>
        Assert.Equal(expected, _reader.TopMemoryProcesses(n).Count);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(50, 50)]
    [InlineData(51, 50)]
    [InlineData(1000, 50)]
    public void TopMemoryProcesses_never_returns_more_than_50(int n, int expected)
    {
        for (var pid = 1; pid <= 60; pid++)
        {
            var dir = Path.Combine(_tmp, "proc", pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "status"), $"Name:\tp{pid}\nVmRSS:\t{pid * 10} kB\n");
        }
        var reader = new MetricsReader(new ProcFs(_tmp));

        var top = reader.TopMemoryProcesses(n);

        Assert.Equal(expected, top.Count);
        Assert.Equal(60, top[0].Pid);
        Assert.All(top, p => Assert.Null(p.Cgroup));
    }
}
