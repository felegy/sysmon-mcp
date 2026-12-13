namespace SysMon.Metrics;

/// <summary>Rates between two observations of one cgroup; each is null if a counter is missing or went backwards.</summary>
/// <param name="CpuPct">100 = one full core.</param>
public sealed record ContainerRate(double? CpuPct, double? ReadMibPerSec, double? WriteMibPerSec, double? CpuThrottledPct = null)
{
    /// <summary>Read plus write MiB/s; null only if both are unknown (one known side counts the other as 0).</summary>
    public double? TotalIoMibPerSec =>
        ReadMibPerSec is null && WriteMibPerSec is null ? null : (ReadMibPerSec ?? 0) + (WriteMibPerSec ?? 0);

    private const double Mib = 1024.0 * 1024;

    /// <summary>Null if the window is not positive. A counter that decreased (cgroup recreated under the same path) gives null for that rate.</summary>
    public static ContainerRate? Between(ContainerUsage prev, ContainerUsage cur, TimeSpan window)
    {
        var sec = window.TotalSeconds;
        if (sec <= 0) return null;
        return new ContainerRate(
            Delta(prev.CpuUsageUsec, cur.CpuUsageUsec) is { } c ? c / 1e6 / sec * 100 : null,
            Delta(prev.IoReadBytes, cur.IoReadBytes) is { } r ? r / Mib / sec : null,
            Delta(prev.IoWriteBytes, cur.IoWriteBytes) is { } w ? w / Mib / sec : null,
            ThrottledPct(prev, cur));
    }

    // Share of the periods of the window in which the cgroup was throttled; null if no period elapsed or a counter is unknown.
    private static double? ThrottledPct(ContainerUsage prev, ContainerUsage cur) =>
        Delta(prev.CpuNrPeriods, cur.CpuNrPeriods) is > 0 and var periods && Delta(prev.CpuNrThrottled, cur.CpuNrThrottled) is { } throttled
            ? Math.Min(100.0, 100.0 * throttled / periods)
            : null;

    private static long? Delta(long? before, long? after) =>
        before is { } b && after is { } a && a >= b ? a - b : null;
}

/// <param name="Source">"monitor" (the running monitor's last two ticks) or "sampled" (two reads taken for this call).</param>
/// <param name="WindowMs">The time between the two observations the rates come from.</param>
/// <param name="ById">Only ids that have a window; their individual rates may still be null.</param>
public sealed record ContainerRates(string Source, double WindowMs, IReadOnlyDictionary<string, ContainerRate> ById)
{
    public static ContainerRates None { get; } = new("sampled", 0, new Dictionary<string, ContainerRate>());
}
