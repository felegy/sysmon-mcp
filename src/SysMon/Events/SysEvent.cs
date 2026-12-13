namespace SysMon.Events;

/// <summary>A top-by-RSS process of an event snapshot. Never carries a command line or environment.</summary>
public sealed record EventProcess(int Pid, string Name, int? Uid, long RssMib, string? ContainerId, string? Unit);

/// <summary>A top-by-memory container of an event snapshot; rates come from the monitor's last two observations.</summary>
public sealed record EventContainer(
    string Id, string Kind, double? MemoryCurrentMib, double? CpuPct, double? IoReadMibPerSec, double? IoWriteMibPerSec,
    double? MemoryAnonMib = null, double? MemoryFileMib = null, double? CpuThrottledPct = null);

/// <summary>A watched cgroup in an event snapshot: its working set and the percentage of its limit (null without a limit).</summary>
public sealed record EventWatched(string Name, double? WorkingSetMib, double? PctOfLimit);

/// <summary>The state of the host when an event happened. Every scalar is null when it was not known.</summary>
public sealed record EventSnapshot(
    double? RamAvailablePct, double? SwapFreePct, double? PsiMemorySomeAvg10, double? PsiMemoryFullAvg10,
    double? PsiIoFullAvg10, double? PsiCpuSomeAvg10, IReadOnlyList<EventProcess> TopProcesses,
    IReadOnlyList<EventContainer> TopContainers, IReadOnlyList<EventWatched>? Watched = null)
{
    /// <summary>The watched cgroups (SYSMON_WATCH_CGROUPS) that exist; empty if none are configured.</summary>
    public IReadOnlyList<EventWatched> Watched { get; init; } = Watched ?? [];

    public static EventSnapshot Empty { get; } = new(null, null, null, null, null, null, [], []);
}

/// <summary>
/// An OOM kill as the <c>earlyoom</c> tool renders it (<c>At</c> is the journal timestamp). <c>Killer</c> is "earlyoom" or
/// "kernel"; the last four fields are only set for kernel kills.
/// </summary>
public sealed record EventKill(
    string? At, string Signal, int Pid, string Name, long? RssMib, int? Uid, string? User, int? Ppid, string? Parent,
    string? Cgroup, string? Unit, string? ContainerId, string? IdentifiedBy, string Killer = "earlyoom",
    string? Constraint = null, string? Memcg = null, long? MemoryMaxMib = null, int? OomScoreAdj = null);

/// <summary>A service lifecycle event: <c>Action</c> is "start" or "stop"; <c>Version</c> is the running server's version.</summary>
public sealed record EventService(string Action, string? Version);

/// <summary>
/// One recorded event. <see cref="Kind"/> is "status" (<see cref="From"/>, <see cref="To"/>, <see cref="Reasons"/> set),
/// "kill" (<see cref="Kill"/> set) or "service" (<see cref="Service"/> set; <see cref="To"/> is the effective status then). <see cref="Dropped"/> counts the events the rate limit discarded just before this one.
/// </summary>
public sealed record SysEvent(
    DateTimeOffset At, string Kind, string? From, string? To, IReadOnlyList<string>? Reasons, EventKill? Kill,
    EventSnapshot Snapshot, int Dropped = 0, EventService? Service = null)
{
    public const string StatusKind = "status";
    public const string KillKind = "kill";
    public const string ServiceKind = "service";
    public const string StartAction = "start";
    public const string StopAction = "stop";
}
