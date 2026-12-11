using System.Globalization;

namespace SysMon.Monitor;

public static class HealthAssessor
{
    public const string Advice =
        "reduce parallel containers/jobs; earlyoom kills the largest process at ~5% free RAM and ~10% free swap";

    public const string IoAdvice =
        "reduce parallel disk-heavy work (image pulls, layer extraction, builds)";

    public const string DiskAdvice =
        "free disk space before starting builds; ask the user before pruning images, volumes or build caches";

    public static bool IsAdvice(string reason) => reason is Advice or IoAdvice or DiskAdvice;

    public static Assessment Assess(Sample sample, Thresholds t)
    {
        var status = HealthStatus.Ok;
        var reasons = new List<string>();

        bool memory, io = false, disk = false;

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

        // "meminfo unavailable" is a reason but not a warning: only raised checks earn advice.
        memory = status != HealthStatus.Ok;

        // avg60 holds the warning through short dips of avg10 (it clears once avg60 falls below io_full_warn, plus
        // the calm samples: within about a minute after a short burst, a few minutes after sustained heavy load, measured
        // about 2.5 minutes after 3 minutes at ~90%), which keeps the status from flapping while the disk load stays high. This stays stateless.
        if (sample.IoPressure?.Full is { } ioFull)
        {
            var limit = Thresholds.Fmt(t.IoFullWarn);
            if (ioFull.Avg10 > t.IoFullWarn)
            {
                Raise(HealthStatus.Warn, $"IO PSI full avg10={Up(ioFull.Avg10)} (> {limit})");
                io = true;
            }
            else if (ioFull.Avg60 > t.IoFullWarn)
            {
                Raise(HealthStatus.Warn, $"IO PSI full avg60={Up(ioFull.Avg60)} (> {limit}), avg10={Up(ioFull.Avg10)}");
                io = true;
            }
        }

        foreach (var d in sample.Disks)
        {
            if (!d.Visible || d.Error is not null) continue;
            if (d.AvailPct is { } avail)
            {
                if (avail < t.DiskCritPct)
                {
                    Raise(HealthStatus.Critical, $"disk {d.MountPoint} available {Down(avail)}% (< {Thresholds.Fmt(t.DiskCritPct)}%)");
                    disk = true;
                }
                else if (avail < t.DiskWarnPct)
                {
                    Raise(HealthStatus.Warn, $"disk {d.MountPoint} available {Down(avail)}% (< {Thresholds.Fmt(t.DiskWarnPct)}%)");
                    disk = true;
                }
            }

            if (d.InodesFreePct is { } inodes && inodes < t.InodeWarnPct)
            {
                Raise(HealthStatus.Warn, $"disk {d.MountPoint} inodes free {Down(inodes)}% (< {Thresholds.Fmt(t.InodeWarnPct)}%)");
                disk = true;
            }
        }

        if (memory) reasons.Add(Advice);
        if (io) reasons.Add(IoAdvice);
        if (disk) reasons.Add(DiskAdvice);
        return new Assessment(status, reasons);
    }

    // Reasons show one decimal, rounded away from the threshold, so the text never contradicts the rule:
    // a value below a "<" threshold is rounded down (19.95 -> 19.9, not 20.0), a value above a ">" threshold is
    // rounded up (10.04 -> 10.1, not 10.0). The inner Round strips binary noise such as 8.3 * 10 = 82.99999...
    private static string Down(double v) => One(Math.Floor(Math.Round(v * 10, 6)) / 10);

    private static string Up(double v) => One(Math.Ceiling(Math.Round(v * 10, 6)) / 10);

    private static string One(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
}
