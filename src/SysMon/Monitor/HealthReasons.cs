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
    /// fresh status; then the advice lines, without duplicates, in memory, RAM drop, IO, disk, CPU, watched-cgroup order: the fresh ones plus, while a
    /// worse status is held, <paramref name="heldAdvice"/> (the advice of the category that raised it). Only if the
    /// status is not ok and no advice is known does the memory advice stand in (e.g. a standalone --check).
    /// </summary>
    public static List<string> Combine(
        HealthStatus status, Assessment fresh, HealthStatus? held, IReadOnlyList<string>? heldAdvice = null)
    {
        var reasons = fresh.Reasons.Where(r => !HealthAssessor.IsAdvice(r)).ToList();
        var isHeld = false;
        if (held is { } worse && worse > fresh.Status)
        {
            isHeld = true;
            reasons.Add($"recovering: status held at {worse.ToWire()} until {CalmSamples} calmer samples");
        }
        var known = fresh.Reasons.Where(HealthAssessor.IsAdvice);
        if (isHeld && heldAdvice is not null) known = known.Concat(heldAdvice.Where(HealthAssessor.IsAdvice));
        var set = known.ToHashSet();
        var advice = new[] { HealthAssessor.Advice, HealthAssessor.RamDropAdvice, HealthAssessor.IoAdvice, HealthAssessor.DiskAdvice, HealthAssessor.CpuAdvice, HealthAssessor.SliceAdvice }
            .Where(set.Contains).ToList();
        if (status != HealthStatus.Ok && advice.Count == 0) advice.Add(HealthAssessor.Advice);
        reasons.AddRange(advice);
        return reasons;
    }
}
