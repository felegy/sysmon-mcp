namespace SysMon.Metrics;

/// <summary>
/// Per-container usage from cgroup v2 files only (no Docker socket). Walks /sys/fs/cgroup breadth-first down to
/// <see cref="MaxDepth"/> levels and at most <see cref="MaxDirectories"/> directories per read (symlinks skipped, children
/// in ordinal order, so a truncated walk is deterministic). Breadth-first, so the shallow system.slice and
/// user@&lt;uid&gt;.service levels are reached before a wide subtree can use up the cap. When the cap is hit the walk stops
/// and the snapshot note says so. A directory recognised as a container or build scope is not descended into.
/// Depth 6 covers rootless runtimes: /user.slice/user-1000.slice/user@1000.service/user.slice/libpod-&lt;id&gt;.scope is level 5.
/// Daemon rows: docker.service and containerd.service under /system.slice (ids "docker.service", "containerd.service") and
/// under /user.slice/user-&lt;uid&gt;.slice/user@&lt;uid&gt;.service/app.slice (ids "docker.service@uid&lt;uid&gt;", ...).
/// BuildKit RUN steps have their own transient cgroups named "&lt;slice&gt;:docker:&lt;buildid&gt;"; they are "build" rows with the id
/// "build:&lt;buildid&gt;" and exist only while the step runs.
/// Only proc/&lt;pid&gt;/comm is read for processes, never cmdline or environ.
/// </summary>
public sealed class ContainerReader(ProcFs fs)
{
    public const int MaxDepth = 6;
    public const int MaxDirectories = 2000;
    /// <summary>How many levels of child cgroups below the scope are searched for the main process (rootless Podman: container/init is 2).</summary>
    public const int MainSearchDepth = 3;
    /// <summary>How many descendant cgroup directories are examined per row when searching for the main process.</summary>
    public const int MainSearchDirectories = 16;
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
        var truncated = Walk(memTotal, rows);

        foreach (var (unit, runtime) in Daemons)
        {
            var path = "/system.slice/" + unit;
            if (fs.DirectoryExists(Root + path)) rows.Add(Measure(unit, "daemon", runtime, path, memTotal));
        }
        // Rootless daemons live in the user's systemd manager.
        foreach (var user in fs.SubDirectories(Root + "/user.slice"))
        {
            var uid = UserSliceUid(user);
            if (uid is null) continue;
            foreach (var (unit, runtime) in Daemons)
            {
                var path = $"/user.slice/{user}/user@{uid}.service/app.slice/{unit}";
                if (fs.DirectoryExists(Root + path)) rows.Add(Measure($"{unit}@uid{uid}", "daemon", runtime, path, memTotal));
            }
        }
        return new ContainerSnapshot(2, rows, truncated ? $"cgroup walk truncated after {MaxDirectories} directories; some containers may be missing" : null);
    }

    private static readonly (string Unit, string Runtime)[] Daemons = [("docker.service", "docker"), ("containerd.service", "containerd")];

    // "user-1000.slice" -> "1000"; anything else (or a non-numeric uid) -> null.
    private static string? UserSliceUid(string name)
    {
        if (!name.StartsWith("user-", StringComparison.Ordinal) || !name.EndsWith(".slice", StringComparison.Ordinal)) return null;
        var uid = name["user-".Length..^".slice".Length];
        return uid.Length is > 0 and <= 10 && uid.All(char.IsAsciiDigit) ? uid : null;
    }

    // Breadth-first; returns true when the directory cap stopped the walk.
    private bool Walk(long? memTotal, List<ContainerUsage> rows)
    {
        var visited = 0;
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue(("", 0));
        while (queue.Count > 0)
        {
            var (relative, depth) = queue.Dequeue();
            foreach (var name in fs.SubDirectories(Root + relative))
            {
                if (visited >= MaxDirectories) return true;
                visited++;
                var path = relative + "/" + name;
                if (CgroupParser.IdentifyBuild(name) is { } build)
                    rows.Add(Measure("build:" + build, "build", "docker", path, memTotal));
                else if (CgroupParser.Identify(path) is { } c)
                    rows.Add(Measure(c.Id, "container", c.Runtime, path, memTotal));
                else if (depth + 1 < MaxDepth)
                    queue.Enqueue((path, depth + 1));
            }
        }
        return false;
    }

    private ContainerUsage Measure(string id, string kind, string runtime, string path, long? memTotal)
    {
        string? Text(string file) => fs.ReadText($"{Root}{path}/{file}");
        PsiResource? Psi(string file) => Text(file) is { } t ? PsiParser.Parse(t) : null;

        var current = CgroupFileParser.Counter(Text("memory.current"));
        var events = Text("memory.events");
        var cpuStat = Text("cpu.stat");
        var memStat = Text("memory.stat");
        var (read, write) = CgroupFileParser.IoBytes(Text("io.stat"));
        double? pct = current is { } cur && memTotal is > 0 ? 100.0 * cur / memTotal : null;

        return new ContainerUsage(
            id, kind, runtime, path,
            current, CgroupFileParser.Counter(Text("memory.peak")), CgroupFileParser.Counter(Text("memory.max")), pct,
            CgroupFileParser.Keyed(events, "oom"), CgroupFileParser.Keyed(events, "oom_kill"),
            CgroupFileParser.Counter(Text("pids.current")), CgroupFileParser.Keyed(cpuStat, "usage_usec"), read, write,
            Psi("cpu.pressure"), Psi("memory.pressure"), Psi("io.pressure"), MainProcess(path),
            CgroupFileParser.Keyed(memStat, "anon"), CgroupFileParser.Keyed(memStat, "file"),
            CgroupFileParser.CpuMaxCores(Text("cpu.max")), CgroupFileParser.Keyed(cpuStat, "nr_periods"),
            CgroupFileParser.Keyed(cpuStat, "nr_throttled"), CgroupFileParser.Keyed(cpuStat, "throttled_usec"));
    }

    // The first PID of the cgroup itself, else of its descendant cgroups: breadth-first, children in ordinal order, at most
    // MainSearchDepth levels and MainSearchDirectories directories (symlinks skipped). Only /proc/<pid>/comm is read.
    private string? MainProcess(string path)
    {
        var pid = CgroupFileParser.FirstPid(fs.ReadText($"{Root}{path}/cgroup.procs"));
        if (pid is null)
        {
            var queue = new Queue<(string Dir, int Depth)>();
            queue.Enqueue((path, 0));
            var examined = 0;
            while (pid is null && examined < MainSearchDirectories && queue.TryDequeue(out var cur))
            {
                foreach (var child in fs.SubDirectories(Root + cur.Dir))
                {
                    if (examined++ >= MainSearchDirectories) break;
                    var dir = $"{cur.Dir}/{child}";
                    pid = CgroupFileParser.FirstPid(fs.ReadText($"{Root}{dir}/cgroup.procs"));
                    if (pid is not null) break;
                    if (cur.Depth + 1 < MainSearchDepth) queue.Enqueue((dir, cur.Depth + 1));
                }
            }
        }
        var comm = pid is { } p ? fs.ReadText($"proc/{p}/comm")?.Trim() : null;
        return string.IsNullOrEmpty(comm) ? null : comm;
    }

    private long? MemTotalBytes() => fs.ReadText("proc/meminfo") is { } t ? MemInfoParser.Parse(t)?.TotalBytes : null;
}
