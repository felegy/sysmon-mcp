namespace SysMon.Metrics;

/// <param name="Visible">False if the service's own mount namespace hides this filesystem (all numbers are then null).</param>
/// <param name="BindMounts">Number of OTHER rw mount points of the same device.</param>
/// <param name="DockerData">True if /var/lib/docker (or a path under it) is on this device.</param>
/// <param name="Excluded">True if the mount point matches the exclusion list (SYSMON_DISK_EXCLUDE): listed by the disk tool, ignored by health and peaks.</param>
/// <param name="CanBeCritical">False if none of the device's mount points is in SYSMON_DISK_CRITICAL: a low disk then only warns.</param>
/// <param name="Error">errno name or number if statvfs failed, else null.</param>
public sealed record DiskMount(
    string MountPoint, string FsType, bool Visible, long? SizeBytes, long? AvailBytes, double? AvailPct,
    long? InodesTotal, double? InodesFreePct, int BindMounts = 0, bool DockerData = false, string? Error = null, bool Excluded = false, bool CanBeCritical = true);
