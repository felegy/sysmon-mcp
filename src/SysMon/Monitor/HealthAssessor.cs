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

    /// <param name="ioWarnActive">
    /// An IO warning is already in effect (see <see cref="HealthSnapshot.IoWarnActive"/>). Only then may the avg60 rule keep
    /// it; without it only the avg10 rule can start an IO warning. Callers without monitor state pass false.
    /// </param>
    public static Assessment Assess(Sample sample, Thresholds t, bool ioWarnActive = false)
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

        // IO PSI counts waiting tasks, and a task parked in io_uring (terminals, editors, runtimes) counts as stalled even
        // while every disk is idle. So the PSI condition only raises the warning while a block device is really busy
        // (io_busy_min, from /proc/diskstats io_ticks). The avg10 rule needs activity within the last 10 s; the avg60 hold
        // needs activity within the last 60 s, so it still bridges short idle dips during sustained load. Without disk
        // data (unreadable diskstats, no eligible device, no window yet) the PSI alone decides, as before. This stays stateless:
        // the history lives in the sampler. avg60 holds the warning through short dips of avg10 (it clears once avg60 falls
        // below io_full_warn, plus the calm samples: within about a minute after a short burst, a few minutes after
        // sustained heavy load, measured about 2.5 minutes after 3 minutes at ~90%), which keeps the status from flapping.
        // The avg60 rule only keeps a warning that is already in effect (ioWarnActive); it never starts one, otherwise a
        // decaying avg60 plus a blip of background disk activity would re-arm the warning right after it cleared.
        var notes = new List<string>();
        var ioWithoutDisk = false;
        if (sample.IoPressure?.Full is { } ioFull)
        {
            var limit = Thresholds.Fmt(t.IoFullWarn);
            var psi10 = ioFull.Avg10 > t.IoFullWarn;
            var psi60 = ioFull.Avg60 > t.IoFullWarn;
            var busy = sample.DiskBusy;
            if (psi10 && (busy is null || busy.Max10 >= t.IoBusyMin))
            {
                Raise(HealthStatus.Warn, $"IO PSI full avg10={Up(ioFull.Avg10)} (> {limit})");
                io = true;
            }
            else if (ioWarnActive && psi60 && (busy is null || busy.Max60 >= t.IoBusyMin))
            {
                Raise(HealthStatus.Warn, $"IO PSI full avg60={Up(ioFull.Avg60)} (> {limit}), avg10={Up(ioFull.Avg10)}");
                io = true;
            }
            else if ((psi10 || psi60) && busy is not null && (psi10 || busy.Max60 < t.IoBusyMin))
            {
                var label = psi10 ? $"avg10={Up(ioFull.Avg10)}" : $"avg60={Up(ioFull.Avg60)}";
                var seen = psi10 ? busy.Max10 : busy.Max60;
                notes.Add($"IO PSI full {label} but disks idle (busy {Down(seen)}% < {Thresholds.Fmt(t.IoBusyMin)}%): "
                    + "likely io_uring or other non-disk waits; not counted");
                ioWithoutDisk = true;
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
        return new Assessment(status, reasons, notes, ioWithoutDisk) { IoWarning = io };
    }

    // Reasons show one decimal, rounded away from the threshold, so the text never contradicts the rule:
    // a value below a "<" threshold is rounded down (19.95 -> 19.9, not 20.0), a value above a ">" threshold is
    // rounded up (10.04 -> 10.1, not 10.0). The inner Round strips binary noise such as 8.3 * 10 = 82.99999...
    private static string Down(double v) => One(Math.Floor(Math.Round(v * 10, 6)) / 10);

    private static string Up(double v) => One(Math.Ceiling(Math.Round(v * 10, 6)) / 10);

    private static string One(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
}
