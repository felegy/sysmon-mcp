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
}
