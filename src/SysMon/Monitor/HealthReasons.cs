namespace SysMon.Monitor;

/// <summary>
/// The reasons shown with a status, shared by the health tool/resource and the legacy push so both say the same thing.
/// </summary>
public static class HealthReasons
{
    /// <summary>Matches the monitor's default hysteresis (5 consecutive calmer samples).</summary>
    public const int CalmSamples = 5;

    /// <summary>
    /// The fresh reasons without the advice line; a "recovering" line when <paramref name="held"/> is worse than the
    /// fresh status; then the advice line, exactly once, whenever <paramref name="status"/> is not ok.
    /// </summary>
    public static List<string> Combine(HealthStatus status, Assessment fresh, HealthStatus? held)
    {
        var reasons = fresh.Reasons.Where(r => r != HealthAssessor.Advice).ToList();
        if (held is { } worse && worse > fresh.Status)
            reasons.Add($"recovering: status held at {worse.ToWire()} until {CalmSamples} calmer samples");
        if (status != HealthStatus.Ok) reasons.Add(HealthAssessor.Advice);
        return reasons;
    }
}
