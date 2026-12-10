using System.Globalization;

namespace SysMon.Monitor;

public static class HealthAssessor
{
    public const string Advice =
        "reduce parallel containers/jobs; earlyoom kills the largest process at ~5% free RAM and ~10% free swap";

    public static Assessment Assess(Sample sample, Thresholds t)
    {
        var status = HealthStatus.Ok;
        var reasons = new List<string>();

        void Raise(HealthStatus s, string reason)
        {
            if (s > status) status = s;
            reasons.Add(reason);
        }

        if (sample.Memory is { } mem)
        {
            var avail = mem.AvailablePct;
            if (avail < t.RamCritPct)
                Raise(HealthStatus.Critical, $"RAM available {One(avail)}% (< {Thresholds.Fmt(t.RamCritPct)}%)");
            else if (avail < t.RamWarnPct)
                Raise(HealthStatus.Warn, $"RAM available {One(avail)}% (< {Thresholds.Fmt(t.RamWarnPct)}%)");

            if (mem.SwapFreePct is { } swap && swap < t.SwapWarnPct)
                Raise(HealthStatus.Warn, $"swap free {One(swap)}% (< {Thresholds.Fmt(t.SwapWarnPct)}%)");
        }
        else
        {
            reasons.Add("meminfo unavailable");
        }

        var psi = sample.MemoryPressure;
        if (psi?.Full is { } full && full.Avg10 > t.PsiFullCrit)
            Raise(HealthStatus.Critical, $"memory PSI full avg10={One(full.Avg10)} (> {Thresholds.Fmt(t.PsiFullCrit)})");
        else if (psi?.Some is { } some && some.Avg10 > t.PsiSomeWarn)
            Raise(HealthStatus.Warn, $"memory PSI some avg10={One(some.Avg10)} (> {Thresholds.Fmt(t.PsiSomeWarn)})");

        if (status != HealthStatus.Ok) reasons.Add(Advice);
        return new Assessment(status, reasons);
    }

    private static string One(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
}
