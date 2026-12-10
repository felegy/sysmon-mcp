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
                Raise(HealthStatus.Critical, $"RAM available {Down(avail)}% (< {Thresholds.Fmt(t.RamCritPct)}%)");
            else if (avail < t.RamWarnPct)
                Raise(HealthStatus.Warn, $"RAM available {Down(avail)}% (< {Thresholds.Fmt(t.RamWarnPct)}%)");

            if (mem.SwapFreePct is { } swap && swap < t.SwapWarnPct)
                Raise(HealthStatus.Warn, $"swap free {Down(swap)}% (< {Thresholds.Fmt(t.SwapWarnPct)}%)");
        }
        else
        {
            reasons.Add("meminfo unavailable");
        }

        var psi = sample.MemoryPressure;
        if (psi?.Full is { } full && full.Avg10 > t.PsiFullCrit)
            Raise(HealthStatus.Critical, $"memory PSI full avg10={Up(full.Avg10)} (> {Thresholds.Fmt(t.PsiFullCrit)})");
        else if (psi?.Some is { } some && some.Avg10 > t.PsiSomeWarn)
            Raise(HealthStatus.Warn, $"memory PSI some avg10={Up(some.Avg10)} (> {Thresholds.Fmt(t.PsiSomeWarn)})");

        if (status != HealthStatus.Ok) reasons.Add(Advice);
        return new Assessment(status, reasons);
    }

    // Reasons show one decimal, rounded away from the threshold, so the text never contradicts the rule:
    // a value below a "<" threshold is rounded down (19.95 -> 19.9, not 20.0), a value above a ">" threshold is
    // rounded up (10.04 -> 10.1, not 10.0). The inner Round strips binary noise such as 8.3 * 10 = 82.99999...
    private static string Down(double v) => One(Math.Floor(Math.Round(v * 10, 6)) / 10);

    private static string Up(double v) => One(Math.Ceiling(Math.Round(v * 10, 6)) / 10);

    private static string One(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
}
