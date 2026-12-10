namespace SysMon.Monitor;

/// <summary>
/// The reasons shown with a status, shared by the health tool/resource and the legacy push so both say the same thing.
/// </summary>
public static class HealthReasons
{
    /// <summary>Matches the monitor's default hysteresis (5 consecutive calmer samples).</summary>
    public const int CalmSamples = 5;

    /// <summary>
    /// The fresh reasons without the advice lines; a "recovering" line when <paramref name="held"/> is worse than the
    /// fresh status; then the fresh cause-specific advice lines (memory, IO, disk order). If the status is not ok but
    /// the fresh assessment raised nothing (a held status), the memory advice stands in, so there is always advice.
    /// </summary>
    public static List<string> Combine(HealthStatus status, Assessment fresh, HealthStatus? held)
    {
        var reasons = fresh.Reasons.Where(r => !HealthAssessor.IsAdvice(r)).ToList();
        if (held is { } worse && worse > fresh.Status)
            reasons.Add($"recovering: status held at {worse.ToWire()} until {CalmSamples} calmer samples");
        var advice = fresh.Reasons.Where(HealthAssessor.IsAdvice).ToList();
        if (status != HealthStatus.Ok && advice.Count == 0) advice.Add(HealthAssessor.Advice);
        reasons.AddRange(advice);
        return reasons;
    }
}
