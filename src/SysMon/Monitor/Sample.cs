using SysMon.Metrics;

namespace SysMon.Monitor;

/// <param name="IoPressure">/proc/pressure/io; null if unreadable.</param>
/// <param name="DiskBusy">Block device utilisation and queue depth; null if /proc/diskstats gave no usable window.</param>
/// <param name="CpuPressure">/proc/pressure/cpu (host); null if unreadable. Only its <c>some</c> line is used.</param>
/// <param name="Server">The server's own RSS and peak (VmHWM); null if /proc/self/status is unreadable.</param>
/// <param name="Watched">One entry per watched cgroup, present or not.</param>
/// <param name="Disks">Writable real filesystems (visible or not) without the excluded mounts; possibly a few seconds old, see <see cref="Sampler"/>.</param>
public sealed record Sample(
    DateTimeOffset At, MemInfo? Memory, PsiResource? MemoryPressure, long? OomKillTotal,
    PsiResource? IoPressure, IReadOnlyList<DiskMount> Disks, DiskBusy? DiskBusy = null, PsiResource? CpuPressure = null,
    ServerMemory? Server = null, IReadOnlyList<WatchedUsage>? Watched = null)
{
    /// <summary>The watched cgroups (SYSMON_WATCH_CGROUPS), in configuration order; empty if none.</summary>
    public IReadOnlyList<WatchedUsage> Watched { get; init; } = Watched ?? [];
}
