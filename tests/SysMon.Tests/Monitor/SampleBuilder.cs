using SysMon.Metrics;
using SysMon.Monitor;

namespace SysMon.Tests.Monitor;

internal static class SampleBuilder
{
    /// <summary>The CPU warning is off by default; tests of the warn rule opt in with this.</summary>
    public static readonly Thresholds CpuWarnOn = Thresholds.Default with { CpuWarn = 50 };

    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Total 1000 B so that availablePct maps directly onto bytes. swapFreePct null means no swap.</summary>
    public static Sample Make(
        double availablePct = 50, double? swapFreePct = 100, double? some = 0, double? full = 0,
        bool memory = true, bool psi = true, long? oom = null, DateTimeOffset? at = null,
        double? ioFull = null, double? ioSome = 0, double ioFull60 = 0, IReadOnlyList<DiskMount>? disks = null,
        DiskBusy? busy = null, double? cpuSome10 = null, double cpuSome60 = 0, double? cpuFull10 = null,
        long? serverRssBytes = null, long? someTotalUs = null, long? fullTotalUs = null)
    {
        MemInfo? mem = null;
        if (memory)
        {
            mem = swapFreePct is null
                ? new MemInfo(1_000_000, (long)Math.Round(availablePct * 10_000), 0, 0)
                : new MemInfo(1_000_000, (long)Math.Round(availablePct * 10_000), 1_000_000, (long)Math.Round(swapFreePct.Value * 10_000));
        }

        // The memory PSI totals grow like a 100% stall by default (one microsecond per microsecond since T0), so the
        // short-window rate never clears a condition unless a test sets the totals itself.
        var elapsedUs = (long)((at ?? T0) - T0).TotalMilliseconds * 1000;
        PsiResource? p = psi
            ? new PsiResource(some is null ? null : new PsiLine(some.Value, 0, 0, someTotalUs ?? elapsedUs),
                full is null ? null : new PsiLine(full.Value, 0, 0, fullTotalUs ?? elapsedUs))
            : null;
        PsiResource? io = ioFull is null
            ? null
            : new PsiResource(ioSome is null ? null : new PsiLine(ioSome.Value, 0, 0, 0), new PsiLine(ioFull.Value, ioFull60, 0, 0));
        PsiResource? cpu = cpuSome10 is null
            ? null
            : new PsiResource(new PsiLine(cpuSome10.Value, cpuSome60, 0, 0), cpuFull10 is null ? null : new PsiLine(cpuFull10.Value, cpuFull10.Value, 0, 0));
        return new Sample(at ?? T0, mem, p, oom, io, disks ?? [], busy, cpu,
            serverRssBytes is { } rss ? new ServerMemory(rss, rss) : null);
    }

    /// <summary>A visible disk with the given free percentages (inodes null like btrfs unless given).</summary>
    public static DiskMount Disk(string mount, double? availPct = 50, double? inodesFreePct = 50, bool visible = true,
        string? error = null, bool docker = false) =>
        new(mount, "ext4", visible, visible ? 1L << 30 : null, visible && availPct is { } a ? (long)(a * (1L << 30) / 100) : null,
            availPct, inodesFreePct is null ? null : 1000, inodesFreePct, 0, docker, error);
}
