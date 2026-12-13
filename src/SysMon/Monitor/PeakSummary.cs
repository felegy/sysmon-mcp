namespace SysMon.Monitor;

public sealed record PeakSummary(
    double WindowSeconds,
    int SampleCount,
    double? MinRamAvailablePct,
    double? MinRamAvailableMib,
    double? MinSwapFreePct,
    double? MaxPsiSomeAvg10,
    double? MaxPsiFullAvg10,
    HealthStatus WorstStatus,
    long? KernelOomKills,
    IReadOnlyList<Transition> Transitions,
    double? MaxPsiIoFullAvg10 = null,
    double? MinDiskAvailablePct = null,
    string? MinDiskMount = null,
    IReadOnlyList<ContainerPeak>? Containers = null,
    double? MinDockerDataAvailablePct = null,
    double? MaxPsiCpuSomeAvg10 = null,
    double? MaxRamDropPp = null,
    double? MaxServerRssMib = null,
    IReadOnlyList<WatchedPeak>? Watched = null);
