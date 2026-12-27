using System.Globalization;

namespace SysMon.Monitor;

public sealed record Thresholds(
    double RamWarnPct = 20,
    double RamCritPct = 10,
    double SwapWarnPct = 15,
    double PsiSomeWarn = 20,
    double PsiFullCrit = 10,
    double IoFullWarn = 20,
    double IoNote = 10,
    double DiskWarnPct = 10,
    double DiskCritPct = 5,
    double InodeWarnPct = 10,
    double IoBusyMin = 80,
    double IoQueueMin = 1,
    double CpuNote = 50,
    double CpuWarn = 0,
    double RamDropPp = 15,
    double RamDropWindowS = 10,
    double RamDropHorizonS = 30,
    double RamBand = 2,
    double SwapBand = 2,
    double PsiFastWindowS = 2,
    double SliceWarnPct = 90,
    double SliceCritPct = 95,
    double SliceBand = 2,
    double DiskCritGib = 5)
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
    /// Parses "ram_warn=20,ram_crit=10,swap_warn=15,psi_some_warn=20,psi_full_crit=10,io_full_warn=20,io_note=10,disk_warn=10,disk_crit=5,inode_warn=10,io_busy_min=80,io_queue_min=1,cpu_note=50,cpu_warn=0,ram_drop_pp=15,ram_drop_window_s=10,ram_drop_horizon_s=30,ram_band=2,swap_band=2,psi_fast_window_s=2,slice_warn=90,slice_crit=95,slice_band=2,disk_crit_gib=5". disk_crit only counts below disk_crit_gib GiB (0: on any size). swap_warn only counts below twice ram_warn RAM available (ram_warn 0: always). A ram_warn, ram_crit, swap_warn, disk_warn, disk_crit, inode_warn, io_note, cpu_note, cpu_warn or ram_drop_pp of 0 disables that rule; a band of 0 disables that hysteresis band; a psi_fast_window_s of 0 disables the short-window memory PSI check; slice_* rules apply to the cgroups of SYSMON_WATCH_CGROUPS (slice_band 0 disables that band). Never throws: every bad item
    /// adds an error and keeps that key's default.
    /// </summary>
    public static (Thresholds Value, IReadOnlyList<string> Errors) Parse(string? spec)
    {
        var errors = new List<string>();
        var d = Default;
        if (string.IsNullOrWhiteSpace(spec)) return (d, errors);

        double ramWarn = d.RamWarnPct, ramCrit = d.RamCritPct, swapWarn = d.SwapWarnPct,
            psiSome = d.PsiSomeWarn, psiFull = d.PsiFullCrit, ioFull = d.IoFullWarn, ioNote = d.IoNote,
            diskWarn = d.DiskWarnPct, diskCrit = d.DiskCritPct, inodeWarn = d.InodeWarnPct, ioBusy = d.IoBusyMin, ioQueue = d.IoQueueMin,
            cpuNote = d.CpuNote, cpuWarn = d.CpuWarn, dropPp = d.RamDropPp, dropWindow = d.RamDropWindowS,
            dropHorizon = d.RamDropHorizonS, ramBand = d.RamBand, swapBand = d.SwapBand, psiFast = d.PsiFastWindowS,
            sliceWarn = d.SliceWarnPct, sliceCrit = d.SliceCritPct, sliceBand = d.SliceBand, diskCritGib = d.DiskCritGib;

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
                or "io_full_warn" or "io_note" or "disk_warn" or "disk_crit" or "inode_warn" or "io_busy_min" or "io_queue_min" or "cpu_note" or "cpu_warn"
                or "ram_drop_pp" or "ram_drop_window_s" or "ram_drop_horizon_s" or "ram_band" or "swap_band" or "psi_fast_window_s"
                or "slice_warn" or "slice_crit" or "slice_band" or "disk_crit_gib"))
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

            var (min, max) = key switch
            {
                "io_queue_min" => (0, 1000),
                "ram_drop_window_s" => (1, 300),
                "ram_drop_horizon_s" => (1, 3600),
                "ram_band" or "swap_band" or "slice_band" => (0, 50),
                "psi_fast_window_s" => (0, 60),
                "disk_crit_gib" => (0, 100_000),
                _ => (0, 100),
            };
            if (value < min || value > max)
            {
                errors.Add($"threshold '{key}': {text} is outside {min}..{max}");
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
                case "io_note": ioNote = value; break;
                case "disk_warn": diskWarn = value; break;
                case "disk_crit": diskCrit = value; break;
                case "inode_warn": inodeWarn = value; break;
                case "io_busy_min": ioBusy = value; break;
                case "io_queue_min": ioQueue = value; break;
                case "cpu_note": cpuNote = value; break;
                case "cpu_warn": cpuWarn = value; break;
                case "ram_drop_pp": dropPp = value; break;
                case "ram_drop_window_s": dropWindow = value; break;
                case "ram_drop_horizon_s": dropHorizon = value; break;
                case "ram_band": ramBand = value; break;
                case "swap_band": swapBand = value; break;
                case "slice_warn": sliceWarn = value; break;
                case "slice_crit": sliceCrit = value; break;
                case "slice_band": sliceBand = value; break;
                case "disk_crit_gib": diskCritGib = value; break;
                default: psiFast = value; break;
            }
        }

        // A warn limit of 0 switches the warning off, so there is nothing for the critical limit to stay below.
        if (ramWarn > 0 && ramCrit >= ramWarn)
        {
            errors.Add($"threshold ram_crit ({Fmt(ramCrit)}) must be below ram_warn ({Fmt(ramWarn)}); RAM thresholds reset to defaults");
            ramWarn = d.RamWarnPct;
            ramCrit = d.RamCritPct;
        }

        if (diskWarn > 0 && diskCrit >= diskWarn)
        {
            errors.Add($"threshold disk_crit ({Fmt(diskCrit)}) must be below disk_warn ({Fmt(diskWarn)}); disk thresholds reset to defaults");
            diskWarn = d.DiskWarnPct;
            diskCrit = d.DiskCritPct;
        }

        if (sliceWarn >= 100 || sliceWarn > sliceCrit)
        {
            errors.Add($"threshold slice_warn ({Fmt(sliceWarn)}) must be below 100 and not above slice_crit ({Fmt(sliceCrit)}); slice thresholds reset to defaults");
            sliceWarn = d.SliceWarnPct;
            sliceCrit = d.SliceCritPct;
        }

        return (new Thresholds(ramWarn, ramCrit, swapWarn, psiSome, psiFull, ioFull, ioNote, diskWarn, diskCrit, inodeWarn, ioBusy, ioQueue, cpuNote, cpuWarn,
            dropPp, dropWindow, dropHorizon, ramBand, swapBand, psiFast, sliceWarn, sliceCrit, sliceBand, diskCritGib), errors);
    }

    internal static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
