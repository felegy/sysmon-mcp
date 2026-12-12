namespace SysMon.Metrics;

public sealed class MetricsReader(ProcFs fs, IFsStats? fsStats = null, DiskExclusion? diskExclusion = null)
{
    private readonly DiskReader _disks = new(fs, fsStats ?? new LinuxFsStats(), diskExclusion);

    private readonly ContainerReader _containers = new(fs);

    private const int MinTop = 1;
    private const int MaxTop = 50;

    public MemInfo? Memory() => Parse("proc/meminfo", MemInfoParser.Parse);

    public PressureInfo Pressure() => new(
        Parse("proc/pressure/cpu", PsiParser.Parse),
        MemoryPressure(),
        IoPressure());

    /// <summary>Reads only /proc/pressure/memory (what the monitor needs every tick).</summary>
    public PsiResource? MemoryPressure() => Parse("proc/pressure/memory", PsiParser.Parse);

    /// <summary>Reads only /proc/pressure/io (the monitor reads it every tick).</summary>
    public PsiResource? IoPressure() => Parse("proc/pressure/io", PsiParser.Parse);

    public IReadOnlyList<ZramDevice> Zram()
    {
        var devices = new List<ZramDevice>();
        foreach (var name in fs.ZramDevices())
        {
            var mmStat = fs.ReadText($"sys/block/{name}/mm_stat");
            if (mmStat is null) continue;
            var device = ZramParser.Parse(name, mmStat, fs.ReadText($"sys/block/{name}/disksize"));
            if (device is not null) devices.Add(device);
        }
        return devices;
    }

    public (LoadAvg? Load, int Cpus) Load() =>
        (Parse("proc/loadavg", LoadAvgParser.Parse), Environment.ProcessorCount);

    /// <summary>The n processes with the largest RSS (n clamped to 1..50). Unreadable PIDs and RSS 0 are skipped.</summary>
    public IReadOnlyList<ProcessMem> TopMemoryProcesses(int n)
    {
        n = Math.Clamp(n, MinTop, MaxTop);

        var candidates = new List<(int Pid, ProcStatus Status)>();
        foreach (var pid in fs.Pids())
        {
            var status = Parse($"proc/{pid}/status", ProcStatusParser.Parse);
            if (status is { RssBytes: > 0 }) candidates.Add((pid, status));
        }

        var result = new List<ProcessMem>(n);
        foreach (var (pid, status) in candidates
                     .OrderByDescending(c => c.Status.RssBytes)
                     .ThenBy(c => c.Pid)
                     .Take(n))
        {
            var cgroup = Parse($"proc/{pid}/cgroup", CgroupParser.Parse);
            result.Add(new ProcessMem(pid, status.Name, status.RssBytes, cgroup?.Path, cgroup?.ContainerId));
        }
        return result;
    }

    /// <summary>Space and inodes of the writable real filesystems, sorted by mount point; excluded mounts are flagged, not dropped.</summary>
    public IReadOnlyList<DiskMount> Disks() => _disks.Read();

    /// <summary>Raw per-container cgroup counters (cgroup v2 only), unsorted; the tool sorts and limits.</summary>
    public ContainerSnapshot Containers() => _containers.Read();

    /// <summary>
    /// io_ticks and weighted I/O time of the bottom-layer block disks: names in /sys/block (so no partitions), zram, loop
    /// and ram dropped by the parser, and no stacked devices (dm-*, md*: a non-empty /sys/block/NAME/slaves). A stacked
    /// device shows its own latency (dm-crypt queues) without the physical disk being congested, while real contention
    /// always shows on the members underneath. A slaves directory that is missing or unreadable keeps the device. Null if /proc/diskstats is unreadable or no such device exists.
    /// </summary>
    public DiskIoSnapshot? DiskIo(DateTimeOffset at)
    {
        var text = fs.ReadText("proc/diskstats");
        if (text is null) return null;

        var ticks = new Dictionary<string, long>();
        var weighted = new Dictionary<string, long>();
        foreach (var d in DiskStatsParser.Parse(text))
        {
            if (!fs.DirectoryExists($"sys/block/{d.Name}") || fs.HasEntries($"sys/block/{d.Name}/slaves")) continue;
            ticks[d.Name] = d.IoTicksMs;
            weighted[d.Name] = d.WeightedMs;
        }
        return ticks.Count == 0 ? null : new DiskIoSnapshot(at, ticks, weighted);
    }

    public long? OomKillTotal() => Parse("proc/vmstat", VmStatParser.ParseOomKill);

    private T? Parse<T>(string path, Func<string, T?> parser)
    {
        var text = fs.ReadText(path);
        return text is null ? default : parser(text);
    }
}
