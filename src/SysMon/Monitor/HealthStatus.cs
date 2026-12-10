namespace SysMon.Monitor;

/// <summary>Ordered by severity: a higher value is worse.</summary>
public enum HealthStatus
{
    Ok = 0,
    Warn = 1,
    Critical = 2,
}

public static class HealthStatusExtensions
{
    public static string ToWire(this HealthStatus status) => status switch
    {
        HealthStatus.Ok => "ok",
        HealthStatus.Warn => "warn",
        HealthStatus.Critical => "critical",
        _ => "ok",
    };
}
