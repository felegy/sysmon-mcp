namespace SysMon.Metrics;

public sealed record ProcessMem(int Pid, string Name, long RssBytes, string? Cgroup, string? ContainerId);
