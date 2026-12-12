namespace SysMon.Metrics;

/// <summary>A process with its memory and where it runs. Uid, Ppid and Parent (the parent's comm) are filled where known.</summary>
public sealed record ProcessMem(int Pid, string Name, long RssBytes, string? Cgroup, string? ContainerId,
    int? Uid = null, int? Ppid = null, string? Parent = null);
