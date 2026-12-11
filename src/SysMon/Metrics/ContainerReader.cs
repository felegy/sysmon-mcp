namespace SysMon.Metrics;

/// <summary>
/// Per-container usage from cgroup v2 files only (no Docker socket). Walks /sys/fs/cgroup down to <see cref="MaxDepth"/>
/// levels (symlinks skipped); a directory recognised as a container is not descended into. The docker.service and
/// containerd.service units under system.slice are added as "daemon" rows (the daemon processes themselves). BuildKit RUN
/// steps have their own transient cgroups named "&lt;slice&gt;:docker:&lt;buildid&gt;"; they are "build" rows with the id
/// "build:&lt;buildid&gt;" and exist only while the step runs.
/// Only proc/&lt;pid&gt;/comm is read for processes, never cmdline or environ.
/// </summary>
public sealed class ContainerReader(ProcFs fs)
{
    public const int MaxDepth = 4;
    private const int MaxChildDirsForMain = 8;
    private const string Root = "sys/fs/cgroup";

    public ContainerSnapshot Read()
    {
        if (!fs.FileExists($"{Root}/cgroup.controllers"))
        {
            var version = fs.DirectoryExists($"{Root}/memory") || fs.DirectoryExists($"{Root}/cpu") ? 1 : (int?)null;
            return new ContainerSnapshot(version, [], "cgroup v1 is not supported; no per-container data");
        }

        var memTotal = MemTotalBytes();
        var rows = new List<ContainerUsage>();
        Walk("", 0, memTotal, rows);

        foreach (var (unit, runtime) in new[] { ("docker.service", "docker"), ("containerd.service", "containerd") })
        {
            var path = "/system.slice/" + unit;
            if (fs.DirectoryExists(Root + path)) rows.Add(Measure(unit, "daemon", runtime, path, memTotal));
        }
        return new ContainerSnapshot(2, rows, null);
    }

    private void Walk(string relative, int depth, long? memTotal, List<ContainerUsage> rows)
    {
        if (depth >= MaxDepth) return;
        foreach (var name in fs.SubDirectories(relative.Length == 0 ? Root : Root + relative))
        {
            var path = relative + "/" + name;
            if (CgroupParser.IdentifyBuild(name) is { } build)
                rows.Add(Measure("build:" + build, "build", "docker", path, memTotal));
            else if (CgroupParser.Identify(path) is { } c)
                rows.Add(Measure(c.Id, "container", c.Runtime, path, memTotal));
            else
                Walk(path, depth + 1, memTotal, rows);
        }
    }

    private ContainerUsage Measure(string id, string kind, string runtime, string path, long? memTotal)
    {
        string? Text(string file) => fs.ReadText($"{Root}{path}/{file}");
        PsiResource? Psi(string file) => Text(file) is { } t ? PsiParser.Parse(t) : null;

        var current = CgroupFileParser.Counter(Text("memory.current"));
        var events = Text("memory.events");
        var cpuStat = Text("cpu.stat");
        var (read, write) = CgroupFileParser.IoBytes(Text("io.stat"));
        double? pct = current is { } cur && memTotal is > 0 ? 100.0 * cur / memTotal : null;

        return new ContainerUsage(
            id, kind, runtime, path,
            current, CgroupFileParser.Counter(Text("memory.peak")), CgroupFileParser.Counter(Text("memory.max")), pct,
            CgroupFileParser.Keyed(events, "oom"), CgroupFileParser.Keyed(events, "oom_kill"),
            CgroupFileParser.Counter(Text("pids.current")), CgroupFileParser.Keyed(cpuStat, "usage_usec"), read, write,
            Psi("cpu.pressure"), Psi("memory.pressure"), Psi("io.pressure"), MainProcess(path));
    }

    // The first PID of the cgroup itself, else of its first child cgroups (bounded); only /proc/<pid>/comm is read.
    private string? MainProcess(string path)
    {
        var pid = CgroupFileParser.FirstPid(fs.ReadText($"{Root}{path}/cgroup.procs"));
        if (pid is null)
        {
            foreach (var child in fs.SubDirectories(Root + path).Take(MaxChildDirsForMain))
            {
                pid = CgroupFileParser.FirstPid(fs.ReadText($"{Root}{path}/{child}/cgroup.procs"));
                if (pid is not null) break;
            }
        }
        var comm = pid is { } p ? fs.ReadText($"proc/{p}/comm")?.Trim() : null;
        return string.IsNullOrEmpty(comm) ? null : comm;
    }

    private long? MemTotalBytes() => fs.ReadText("proc/meminfo") is { } t ? MemInfoParser.Parse(t)?.TotalBytes : null;
}
