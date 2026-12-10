namespace SysMon.Monitor;

public sealed record HealthSnapshot(Sample Sample, Assessment Raw, HealthStatus Effective, DateTimeOffset At);
