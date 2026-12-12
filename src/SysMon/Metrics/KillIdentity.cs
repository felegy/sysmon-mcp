namespace SysMon.Metrics;

/// <summary>
/// Who a killed process was. <see cref="IdentifiedBy"/> is "live" (read from /proc when the kill line arrived),
/// "snapshot" (found in the monitor's top-process snapshot) or null (the process was gone and not in the snapshot;
/// then only <see cref="Uid"/> and <see cref="User"/> from the log line may be set).
/// </summary>
public sealed record KillIdentity(
    int? Uid, string? User, int? Ppid, string? Parent, string? Cgroup, string? Unit, string? ContainerId, string? IdentifiedBy)
{
    public static KillIdentity Unknown { get; } = new(null, null, null, null, null, null, null, null);
}
