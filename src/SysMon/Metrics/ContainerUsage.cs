namespace SysMon.Metrics;

/// <summary>Raw cgroup counters of one container (or container daemon) cgroup; every value is null if its file is unusable.</summary>
/// <param name="Kind">"container", "daemon" or "build" (a BuildKit RUN step, id "build:&lt;buildid&gt;").</param>
/// <param name="Cgroup">Path relative to the cgroup root, e.g. /system.slice/docker-&lt;id&gt;.scope.</param>
/// <param name="MemoryMaxBytes">Null when unlimited ("max").</param>
/// <param name="MemoryAnonBytes">memory.stat anon (process memory); MemoryFileBytes is memory.stat file (page cache, mostly reclaimable). Null when memory.stat is unusable.</param>
/// <param name="CpuMaxCores">cpu.max quota / period in cores; null when the quota is "max" (unlimited) or cpu.max is unusable. CpuNrPeriods, CpuNrThrottled and CpuThrottledUsec are the cumulative cpu.stat nr_periods, nr_throttled and throttled_usec (null when the key is missing).</param>
/// <param name="CpuUsageUsec">Cumulative cpu.stat usage_usec; IoReadBytes/IoWriteBytes are cumulative too (for rates).</param>
public sealed record ContainerUsage(
    string Id, string Kind, string Runtime, string Cgroup,
    long? MemoryCurrentBytes, long? MemoryPeakBytes, long? MemoryMaxBytes, double? MemoryPctOfHost,
    long? OomEvents, long? OomKills, long? Pids, long? CpuUsageUsec, long? IoReadBytes, long? IoWriteBytes,
    PsiResource? CpuPsi, PsiResource? MemoryPsi, PsiResource? IoPsi, string? MainProcess,
    long? MemoryAnonBytes = null, long? MemoryFileBytes = null,
    double? CpuMaxCores = null, long? CpuNrPeriods = null, long? CpuNrThrottled = null, long? CpuThrottledUsec = null);

/// <param name="CgroupVersion">2, 1 (legacy hierarchy seen) or null (no cgroup mount found).</param>
public sealed record ContainerSnapshot(int? CgroupVersion, IReadOnlyList<ContainerUsage> Containers, string? Note);
