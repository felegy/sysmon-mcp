namespace SysMon.Monitor;

/// <param name="Notes">Informational lines that never change the status (for example IO pressure not counted).</param>
/// <param name="IoPsiWithoutDiskActivity">IO PSI is above its limit but no disk is congested, so it was not counted.</param>
public sealed record Assessment(
    HealthStatus Status, IReadOnlyList<string> Reasons, IReadOnlyList<string>? Notes = null, bool IoPsiWithoutDiskActivity = false)
{
    public IReadOnlyList<string> Notes { get; init; } = Notes ?? [];

    /// <summary>An IO PSI reason is among <see cref="Reasons"/>.</summary>
    public bool IoWarning { get; init; }

    /// <summary>A CPU PSI reason is among <see cref="Reasons"/>.</summary>
    public bool CpuWarning { get; init; }

    /// <summary>
    /// The RAM level this assessment stands for: the RAM threshold it breached, or the level the band still holds
    /// (RAM below threshold + band while that level is in effect). Fed back through
    /// <see cref="HealthSnapshot.RamActive"/>.
    /// </summary>
    public HealthStatus RamLevel { get; init; }

    /// <summary>Like <see cref="RamLevel"/> for swap: true if low free swap counts (RAM available is below twice ram_warn too), or a band still holds that warning.</summary>
    public bool SwapWarning { get; init; }

    /// <summary>
    /// The watched-cgroup level this assessment stands for: the slice threshold it breached, or the level the band still
    /// holds. Fed back through <see cref="HealthSnapshot.SliceActive"/>. PSI and OOM-kill reasons do not set it.
    /// </summary>
    public HealthStatus SliceLevel { get; init; }

    /// <summary>
    /// The status this sample does not count as calmer than, although <see cref="Status"/> is lower: the band above a
    /// RAM or swap threshold that is in effect. The hysteresis steps with <see cref="Held"/>, not with <see cref="Status"/>.
    /// </summary>
    public HealthStatus Hold { get; init; }

    /// <summary>The status the hysteresis should see: the raw status, or the band hold if that is worse.</summary>
    public HealthStatus Held => Hold > Status ? Hold : Status;
}
