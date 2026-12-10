namespace SysMon.Monitor;

public sealed record Assessment(HealthStatus Status, IReadOnlyList<string> Reasons);
