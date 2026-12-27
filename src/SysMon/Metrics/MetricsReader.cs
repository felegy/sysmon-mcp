namespace SysMon.Metrics;

public sealed class MetricsReader(ProcFs fs, IFsStats? fsStats = null, MountPatterns? diskExclusion = null, MountPatterns? diskCritical = null)
{
    private readonly DiskReader _disks = new(fs, fsStats ?? new LinuxFsStats(), diskExclusion, diskCritical);

    private readonly ContainerReader _containers = new(fs);

    private const int MinTop = 1;
    private const int MaxTop = 50;

    /// <summary>The server's own VmRSS and VmHWM (only /proc/self/status; never cmdline or environ); null if unreadable.</summary>
    public ServerMemory? OwnMemory() => Parse("proc/self/status", ServerMemoryParser.Parse);

    public MemInfo? Memory() => Parse("proc/meminfo", MemInfoParser.Parse);

    public PressureInfo Pressure() => new(
        CpuPressure(),
        MemoryPressure(),
        IoPressure());

    /// <summary>Reads only /proc/pressure/memory (what the monitor needs every tick).</summary>
    public PsiResource? MemoryPressure() => Parse("proc/pressure/memory", PsiParser.Parse);

    /// <summary>Reads only /proc/pressure/cpu (the monitor reads it every tick).</summary>
    public PsiResource? CpuPressure() => Parse("proc/pressure/cpu", PsiParser.Parse);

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

    /// <summary>
    /// The n processes with the largest RSS (n clamped to 1..50). Unreadable PIDs and RSS 0 are skipped. With
    /// <paramref name="withParent"/> the parent's name (its comm) is read too. Reads only status, cgroup and comm.
    /// </summary>
    public IReadOnlyList<ProcessMem> TopMemoryProcesses(int n, bool withParent = false)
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
            result.Add(Describe(pid, status, withParent));
        return result;
    }

    /// <summary>One process by pid (status, cgroup and the parent's comm; never cmdline or environ), or null if its status is unreadable.</summary>
    public ProcessMem? ReadProcess(int pid) =>
        Parse($"proc/{pid}/status", ProcStatusParser.Parse) is { } status ? Describe(pid, status, withParent: true) : null;

    private ProcessMem Describe(int pid, ProcStatus status, bool withParent)
    {
        var cgroup = Parse($"proc/{pid}/cgroup", CgroupParser.Parse);
        string? parent = null;
        if (withParent && status.PPid is > 0 and var ppid && fs.ReadText($"proc/{ppid}/comm")?.Trim() is { Length: > 0 } comm)
            parent = comm;
        return new ProcessMem(pid, status.Name, status.RssBytes, cgroup?.Path, cgroup?.ContainerId, status.Uid, status.PPid, parent);
    }

    private static readonly TimeSpan PasswdTtl = TimeSpan.FromMinutes(5);
    private readonly Lock _passwdGate = new();
    private IReadOnlyDictionary<int, string>? _passwd;
    private long _passwdAt;

    /// <summary>The user name of a uid from /etc/passwd (read at most every 5 minutes), or null if unknown or unreadable.</summary>
    public string? UserName(int uid)
    {
        lock (_passwdGate)
        {
            var now = Environment.TickCount64;
            if (_passwd is null || now - _passwdAt >= PasswdTtl.TotalMilliseconds || now < _passwdAt)
            {
                _passwd = PasswdParser.Parse(fs.ReadText("etc/passwd"));
                _passwdAt = now;
            }
            return _passwd.TryGetValue(uid, out var name) ? name : null;
        }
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

    /// <summary>
    /// memory.max of a cgroup (absolute path such as <c>/system.slice/docker-&lt;id&gt;.scope</c>) in bytes; null when the cgroup
    /// is gone, has no limit ("max") or the path is not a plain cgroup path.
    /// </summary>
    public long? CgroupMemoryMax(string? path) => CgroupCounter(path, "memory.max");

    /// <summary>memory.peak of a cgroup (kernel 5.19 and later) in bytes; null when unavailable. See <see cref="CgroupMemoryMax"/>.</summary>
    public long? CgroupMemoryPeak(string? path) => CgroupCounter(path, "memory.peak");

    private long? CgroupCounter(string? path, string file)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Contains('\0')) return null;
        foreach (var range in path.AsSpan().Split('/'))
            if (path.AsSpan()[range] is "." or "..") return null;
        return CgroupFileParser.Counter(fs.ReadText($"sys/fs/cgroup{path}/{file}"));
    }

    /// <summary>
    /// The memory files of one watched cgroup (see <see cref="WatchedUsage"/>). The cgroup2 mount is the same one
    /// <see cref="ContainerReader"/> reads. A cgroup that does not exist (yet) gives <c>Present = false</c>, never an error.
    /// </summary>
    public WatchedUsage Watched(WatchedCgroup c)
    {
        var dir = c.Path == "/" ? "sys/fs/cgroup" : "sys/fs/cgroup" + c.Path;
        if (!fs.DirectoryExists(dir)) return WatchedUsage.Absent(c);
        string? Text(string file) => fs.ReadText($"{dir}/{file}");

        var events = Text("memory.events");
        var stat = Text("memory.stat");
        var pressure = Text("memory.pressure");
        return new WatchedUsage(c.Path, c.Name, true,
            CgroupFileParser.Counter(Text("memory.current")), CgroupFileParser.Keyed(stat, "anon"), CgroupFileParser.Keyed(stat, "file"),
            CgroupFileParser.Keyed(stat, "inactive_file"), CgroupFileParser.Counter(Text("memory.high")), CgroupFileParser.Counter(Text("memory.max")),
            CgroupFileParser.Counter(Text("memory.swap.current")), CgroupFileParser.Counter(Text("memory.swap.max")),
            events is null ? null : new WatchedEvents(CgroupFileParser.Keyed(events, "high"), CgroupFileParser.Keyed(events, "max"),
                CgroupFileParser.Keyed(events, "oom"), CgroupFileParser.Keyed(events, "oom_kill")),
            pressure is null ? null : PsiParser.Parse(pressure));
    }

    public long? OomKillTotal() => Parse("proc/vmstat", VmStatParser.ParseOomKill);

    private T? Parse<T>(string path, Func<string, T?> parser)
    {
        var text = fs.ReadText(path);
        return text is null ? default : parser(text);
    }
}
