namespace SysMon.Metrics;

public sealed record CgroupInfo(string Path, string? ContainerId);
