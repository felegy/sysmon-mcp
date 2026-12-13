namespace SysMon.Metrics;

/// <summary>The counters of a cgroup's memory.events; each is null if the file or the key was unreadable.</summary>
public sealed record WatchedEvents(long? High, long? Max, long? Oom, long? OomKill);

/// <summary>
/// One watched cgroup as read in one sample. Every value is null when its file is missing; a cgroup that does not exist
/// (yet) is <c>Present = false</c> with nothing else. <see cref="HighBytes"/> and <see cref="MaxBytes"/> are null for "max"
/// (and for an unreadable file, which is the same for the assessment: no limit).
/// </summary>
/// <param name="OomKillIncrease">Growth of memory.events oom_kill since the monitor's previous observation; 0 on the first.</param>
/// <param name="StallRatePct">
/// Memory PSI full stall rate in percent of wall time since the monitor's previous observation (growth of the total= counter);
/// null if unknown (first observation, interval under half a second, counter missing or reset).
/// </param>
public sealed record WatchedUsage(
    string Path, string Name, bool Present, long? CurrentBytes, long? AnonBytes, long? FileBytes, long? InactiveFileBytes,
    long? HighBytes, long? MaxBytes, long? SwapCurrentBytes, long? SwapMaxBytes, WatchedEvents? Events, PsiResource? Psi,
    long OomKillIncrease = 0, double? StallRatePct = null)
{
    public static WatchedUsage Absent(WatchedCgroup c) =>
        new(c.Path, c.Name, false, null, null, null, null, null, null, null, null, null, null);

    /// <summary>memory.current minus inactive_file (clamped at 0), like Docker and the kubelet; memory.current if inactive_file is unknown.</summary>
    public long? WorkingSetBytes => CurrentBytes is { } c ? Math.Max(0, c - (InactiveFileBytes ?? 0)) : null;

    /// <summary>"high" if memory.high is a number, else "max" if memory.max is, else null (no limit).</summary>
    public string? Limit => HighBytes is not null ? "high" : MaxBytes is not null ? "max" : null;

    public long? LimitBytes => HighBytes ?? MaxBytes;

    public double? PctOfLimit => Pct(WorkingSetBytes, LimitBytes);

    /// <summary>Working set in percent of memory.max (null if that is "max").</summary>
    public double? PctOfMax => Pct(WorkingSetBytes, MaxBytes);

    private static double? Pct(long? used, long? limit) => used is { } u && limit is > 0 ? 100.0 * u / limit.Value : null;
}
