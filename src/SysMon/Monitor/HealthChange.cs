namespace SysMon.Monitor;

public sealed record HealthChange(HealthStatus From, HealthStatus To, HealthSnapshot Snapshot);
