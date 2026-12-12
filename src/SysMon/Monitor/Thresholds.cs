using System.Globalization;

namespace SysMon.Monitor;

public sealed record Thresholds(
    double RamWarnPct = 20,
    double RamCritPct = 10,
    double SwapWarnPct = 15,
    double PsiSomeWarn = 20,
    double PsiFullCrit = 10,
    double IoFullWarn = 10,
    double DiskWarnPct = 10,
    double DiskCritPct = 5,
    double InodeWarnPct = 10,
    double IoBusyMin = 80,
    double IoQueueMin = 1,
    double CpuNote = 50,
    double CpuWarn = 50)
{
    public static Thresholds Default { get; } = new();

    /// <summary>Both IO gate limits are 0: every IO PSI reading counts, whatever the disks do.</summary>
    public bool IoGateOff => IoBusyMin <= 0 && IoQueueMin <= 0;

    /// <summary>
    /// A disk is congested if its average queue depth is at least io_queue_min or its utilisation at least io_busy_min.
    /// A limit of 0 disables that criterion (it is not "always true"); with both at 0 the gate is off.
    /// An unknown queue depth (null) never satisfies the queue criterion.
    /// </summary>
    public bool Congested(double busyPct, double? queueDepth) =>
        IoGateOff
        || (IoBusyMin > 0 && busyPct >= IoBusyMin)
        || (IoQueueMin > 0 && queueDepth is { } q && q >= IoQueueMin);

    /// <summary>
    /// Parses "ram_warn=20,ram_crit=10,swap_warn=15,psi_some_warn=20,psi_full_crit=10,io_full_warn=10,disk_warn=10,disk_crit=5,inode_warn=10,io_busy_min=80,io_queue_min=1,cpu_note=50,cpu_warn=50". A cpu_note or cpu_warn of 0 disables that rule. Never throws: every bad item
    /// adds an error and keeps that key's default.
    /// </summary>
    public static (Thresholds Value, IReadOnlyList<string> Errors) Parse(string? spec)
    {
        var errors = new List<string>();
        var d = Default;
        if (string.IsNullOrWhiteSpace(spec)) return (d, errors);

        double ramWarn = d.RamWarnPct, ramCrit = d.RamCritPct, swapWarn = d.SwapWarnPct,
            psiSome = d.PsiSomeWarn, psiFull = d.PsiFullCrit, ioFull = d.IoFullWarn,
            diskWarn = d.DiskWarnPct, diskCrit = d.DiskCritPct, inodeWarn = d.InodeWarnPct, ioBusy = d.IoBusyMin, ioQueue = d.IoQueueMin,
            cpuNote = d.CpuNote, cpuWarn = d.CpuWarn;

        foreach (var raw in spec.Split(','))
        {
            var item = raw.Trim();
            if (item.Length == 0) continue;

            var eq = item.IndexOf('=');
            if (eq < 0)
            {
                errors.Add($"threshold '{item}': missing '='");
                continue;
            }

            var key = item[..eq].Trim();
            var text = item[(eq + 1)..].Trim();

            if (key is not ("ram_warn" or "ram_crit" or "swap_warn" or "psi_some_warn" or "psi_full_crit"
                or "io_full_warn" or "disk_warn" or "disk_crit" or "inode_warn" or "io_busy_min" or "io_queue_min" or "cpu_note" or "cpu_warn"))
            {
                errors.Add($"threshold '{key}': unknown key");
                continue;
            }

            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || !double.IsFinite(value))
            {
                errors.Add($"threshold '{key}': '{text}' is not a finite number");
                continue;
            }

            var max = key == "io_queue_min" ? 1000 : 100;
            if (value < 0 || value > max)
            {
                errors.Add($"threshold '{key}': {text} is outside 0..{max}");
                continue;
            }

            switch (key)
            {
                case "ram_warn": ramWarn = value; break;
                case "ram_crit": ramCrit = value; break;
                case "swap_warn": swapWarn = value; break;
                case "psi_some_warn": psiSome = value; break;
                case "psi_full_crit": psiFull = value; break;
                case "io_full_warn": ioFull = value; break;
                case "disk_warn": diskWarn = value; break;
                case "disk_crit": diskCrit = value; break;
                case "inode_warn": inodeWarn = value; break;
                case "io_busy_min": ioBusy = value; break;
                case "io_queue_min": ioQueue = value; break;
                case "cpu_note": cpuNote = value; break;
                default: cpuWarn = value; break;
            }
        }

        if (ramCrit >= ramWarn)
        {
            errors.Add($"threshold ram_crit ({Fmt(ramCrit)}) must be below ram_warn ({Fmt(ramWarn)}); RAM thresholds reset to defaults");
            ramWarn = d.RamWarnPct;
            ramCrit = d.RamCritPct;
        }

        if (diskCrit >= diskWarn)
        {
            errors.Add($"threshold disk_crit ({Fmt(diskCrit)}) must be below disk_warn ({Fmt(diskWarn)}); disk thresholds reset to defaults");
            diskWarn = d.DiskWarnPct;
            diskCrit = d.DiskCritPct;
        }

        return (new Thresholds(ramWarn, ramCrit, swapWarn, psiSome, psiFull, ioFull, diskWarn, diskCrit, inodeWarn, ioBusy, ioQueue, cpuNote, cpuWarn), errors);
    }

    internal static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
