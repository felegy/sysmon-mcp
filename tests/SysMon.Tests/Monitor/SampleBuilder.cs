using SysMon.Metrics;
using SysMon.Monitor;

namespace SysMon.Tests.Monitor;

internal static class SampleBuilder
{
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Total 1000 B so that availablePct maps directly onto bytes. swapFreePct null means no swap.</summary>
    public static Sample Make(
        double availablePct = 50, double? swapFreePct = 100, double? some = 0, double? full = 0,
        bool memory = true, bool psi = true, long? oom = null, DateTimeOffset? at = null)
    {
        MemInfo? mem = null;
        if (memory)
        {
            mem = swapFreePct is null
                ? new MemInfo(1_000_000, (long)Math.Round(availablePct * 10_000), 0, 0)
                : new MemInfo(1_000_000, (long)Math.Round(availablePct * 10_000), 1_000_000, (long)Math.Round(swapFreePct.Value * 10_000));
        }

        PsiResource? p = psi
            ? new PsiResource(some is null ? null : new PsiLine(some.Value, 0, 0, 0), full is null ? null : new PsiLine(full.Value, 0, 0, 0))
            : null;
        return new Sample(at ?? T0, mem, p, oom);
    }
}
