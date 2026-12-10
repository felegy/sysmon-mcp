namespace SysMon.Monitor;

public sealed record Transition(DateTimeOffset At, HealthStatus From, HealthStatus To, IReadOnlyList<string> Reasons);
