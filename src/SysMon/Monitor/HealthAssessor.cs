using System.Globalization;
using SysMon.Metrics;

namespace SysMon.Monitor;

public static class HealthAssessor
{
    public const string Advice =
        "reduce parallel containers/jobs";

    public const string IoAdvice =
        "reduce parallel disk-heavy work (image pulls, layer extraction, builds)";

    public const string DiskAdvice =
        "free disk space before starting builds; ask the user before pruning images, volumes or build caches";

    public const string CpuAdvice =
        "reduce parallel CPU-heavy work (make -j, test workers, parallel builds)";

    public const string RamDropAdvice =
        "RAM is falling fast: reduce parallel containers/jobs and do not start memory-heavy work until it levels off";

    public const string SliceAdvice =
        "reduce parallel containers/jobs inside that cgroup; the kernel OOM-kills inside it at MemoryMax (earlyoom does not act there)";

    /// <summary>The kernel offers the three files together, so this stands for all of them.</summary>
    public const string NoPressureNote = "memory, IO and CPU pressure not checked: the kernel gives no PSI";

    public static bool IsAdvice(string reason) => reason is Advice or RamDropAdvice or IoAdvice or DiskAdvice or CpuAdvice or SliceAdvice;

    /// <param name="ioWarnActive">
    /// An IO warning is already in effect (see <see cref="HealthSnapshot.IoWarnActive"/>). Only then may the avg60 rule keep
    /// it; without it only the avg10 rule can start an IO warning. Callers without monitor state pass false.
    /// </param>
    /// <param name="ramActive">
    /// The RAM level in effect (see <see cref="HealthSnapshot.RamActive"/>): while it is set, RAM below its threshold plus
    /// the band is not calmer. Callers without monitor state pass ok.
    /// </param>
    /// <param name="swapWarnActive">Same for swap (see <see cref="HealthSnapshot.SwapWarnActive"/>).</param>
    /// <param name="sliceActive">
    /// The watched-cgroup level in effect (see <see cref="HealthSnapshot.SliceActive"/>): while it is set, a working set
    /// within slice_band pp below its threshold is not calmer. Callers without monitor state pass ok.
    /// </param>
    /// <param name="ramSpan">
    /// The recent fall of RAM available (see <see cref="RamTrend.Span"/>); null if there is too little history. Without it
    /// the fast-drop rule is silent.
    /// </param>
    /// <param name="psiRates">
    /// The memory PSI stall rate over the last psi_fast_window_s (see <see cref="PsiTrend.Rates"/>); null if unknown. It can
    /// only clear a memory PSI condition that the averages would raise, never raise one. Without it the rule is the plain
    /// avg10 rule.
    /// </param>
    public static Assessment Assess(Sample sample, Thresholds t, bool ioWarnActive = false,
        HealthStatus ramActive = HealthStatus.Ok, bool swapWarnActive = false, RamFall? ramSpan = null, PsiRates? psiRates = null,
        HealthStatus sliceActive = HealthStatus.Ok)
    {
        // The order of the rules is the order of their reasons and notes.
        var found = new Findings();
        if (sample.Memory is { } mem)
        {
            CheckRam(mem.AvailablePct, t, ramActive, ramSpan, found);
            CheckSwap(mem, t, swapWarnActive, found);
        }
        else
        {
            found.Reasons.Add("meminfo unavailable");
        }

        // Without PSI three rules are silent, which must not pass for a healthy machine. Only a note: the state is unknown, not bad.
        if (sample is { MemoryPressure: null, IoPressure: null, CpuPressure: null }) found.Notes.Add(NoPressureNote);
        CheckMemoryPressure(sample.MemoryPressure, t, psiRates, found);

        // "meminfo unavailable" is a reason but not a warning: only raised checks earn advice. Taken before the fast fall is
        // raised, which has its own advice.
        var memory = found.Status != HealthStatus.Ok;
        if (found.DropReason is not null) found.Raise(HealthStatus.Warn, found.DropReason);

        CheckIo(sample, t, ioWarnActive, found);
        CheckDisks(sample.Disks, t, found);
        CheckCpu(sample.CpuPressure, t, found);
        CheckWatched(sample.Watched, t, sliceActive, found);

        if (memory) found.Reasons.Add(Advice);
        else if (found.DropReason is not null) found.Reasons.Add(RamDropAdvice);
        if (found.Io) found.Reasons.Add(IoAdvice);
        if (found.Disk) found.Reasons.Add(DiskAdvice);
        if (found.Cpu) found.Reasons.Add(CpuAdvice);
        if (found.Slice) found.Reasons.Add(SliceAdvice);
        return new Assessment(found.Status, found.Reasons, found.Notes, found.IoWithoutDisk)
        {
            IoWarning = found.Io, CpuWarning = found.Cpu, RamLevel = found.RamLevel, SwapWarning = found.SwapLevel, Hold = found.Hold,
            SliceLevel = found.SliceLevel,
        };
    }

    /// <summary>What the rules have found so far. Every rule adds to the same object.</summary>
    private sealed class Findings
    {
        public HealthStatus Status { get; private set; }
        public HealthStatus Hold { get; private set; }
        public List<string> Reasons { get; } = [];
        public List<string> Notes { get; } = [];

        public HealthStatus RamLevel { get; set; }
        public bool SwapLevel { get; set; }
        public HealthStatus SliceLevel { get; set; }

        /// <summary>The reason of the fast-fall rule. It is raised only after the memory PSI rules, see <see cref="Assess"/>.</summary>
        public string? DropReason { get; set; }

        // The categories that raised, for the advice lines.
        public bool Io { get; set; }
        public bool Disk { get; set; }
        public bool Cpu { get; set; }
        public bool Slice { get; set; }

        public bool IoWithoutDisk { get; set; }

        public void Raise(HealthStatus s, string reason)
        {
            if (s > Status) Status = s;
            Reasons.Add(reason);
        }

        public void HoldAt(HealthStatus s)
        {
            if (s > Hold) Hold = s;
        }
    }

    private static void CheckRam(double avail, Thresholds t, HealthStatus ramActive, RamFall? ramSpan, Findings found)
    {
        if (avail < t.RamCritPct)
        {
            found.Raise(HealthStatus.Critical, $"RAM available {Down(avail)}% (< {Thresholds.Fmt(t.RamCritPct)}%)");
            found.RamLevel = HealthStatus.Critical;
        }
        else if (avail < t.RamWarnPct)
        {
            found.Raise(HealthStatus.Warn, $"RAM available {Down(avail)}% (< {Thresholds.Fmt(t.RamWarnPct)}%)");
            found.RamLevel = HealthStatus.Warn;
        }
        else if (t.RamDropPp > 0 && t.RamWarnPct > 0 && ramSpan is { } fall && fall.DropPp >= t.RamDropPp
            && (avail - t.RamWarnPct) / fall.RatePerSecond <= t.RamDropHorizonS)
        {
            // Still above ram_warn, but falling so fast that it gets there within ram_drop_horizon_s: warn early.
            var eta = Math.Max(1, Math.Ceiling((avail - t.RamWarnPct) / fall.RatePerSecond));
            found.DropReason = $"RAM available {Down(avail)}% falling {One(fall.RatePerSecond)} pp/s "
                + $"(\u2212{Thresholds.Fmt(Math.Round(fall.DropPp))} pp in {Thresholds.Fmt(Math.Round(fall.Seconds))} s), "
                + $"reaches {Thresholds.Fmt(t.RamWarnPct)}% in ~{Thresholds.Fmt(eta)} s";
        }

        // The band: a level that is in effect is only left when RAM is at least threshold + band, so a reading that
        // bounces around the threshold does not flap. The status stays the honest one; only the hysteresis sees the hold.
        if (ramActive == HealthStatus.Critical && t.RamBand > 0 && avail >= t.RamCritPct && avail < t.RamCritPct + t.RamBand)
        {
            found.HoldAt(HealthStatus.Critical);
            found.RamLevel = HealthStatus.Critical;
            found.Notes.Add($"RAM available {Down(avail)}% is within {Thresholds.Fmt(t.RamBand)} pp of ram_crit "
                + $"({Thresholds.Fmt(t.RamCritPct)}%): not counted as recovered yet");
        }
        else if (ramActive >= HealthStatus.Warn && t.RamBand > 0 && avail >= t.RamWarnPct && avail < t.RamWarnPct + t.RamBand)
        {
            found.HoldAt(HealthStatus.Warn);
            found.RamLevel = HealthStatus.Warn;
            found.Notes.Add($"RAM available {Down(avail)}% is within {Thresholds.Fmt(t.RamBand)} pp of ram_warn "
                + $"({Thresholds.Fmt(t.RamWarnPct)}%): not counted as recovered yet");
        }
    }

    // Swap. Linux leaves pages in swap that nobody needs, so swap can stay full for a long time on a machine with plenty of
    // free RAM. Low free swap therefore only counts while RAM available is below twice ram_warn; otherwise it is a note.
    // With ram_warn off there is no such limit and swap counts on its own. The RAM limit has the band of the RAM rule, so
    // RAM that bounces around it does not flap. Above the band no swap warning is held, whatever the free swap.
    private static void CheckSwap(MemInfo mem, Thresholds t, bool swapWarnActive, Findings found)
    {
        if (mem.SwapFreePct is not { } swap) return;
        var avail = mem.AvailablePct;
        var ramLimit = 2 * t.RamWarnPct;
        var ramLow = t.RamWarnPct <= 0 || avail < ramLimit;
        var ramInBand = !ramLow && swapWarnActive && t.RamBand > 0 && avail < ramLimit + t.RamBand;
        if (swap < t.SwapWarnPct)
        {
            var text = $"swap free {Down(swap)}% (< {Thresholds.Fmt(t.SwapWarnPct)}%)";
            if (ramLow)
            {
                found.Raise(HealthStatus.Warn, text);
                found.SwapLevel = true;
            }
            else if (ramInBand)
            {
                found.HoldAt(HealthStatus.Warn);
                found.SwapLevel = true;
                found.Notes.Add($"{text} and RAM available {Down(avail)}% is within {Thresholds.Fmt(t.RamBand)} pp of the RAM limit of swap_warn "
                    + $"({Thresholds.Fmt(ramLimit)}%): not counted as recovered yet");
            }
            else
            {
                found.Notes.Add($"{text} but RAM available {Down(avail)}% (>= {Thresholds.Fmt(ramLimit)}%): not counted");
            }
        }
        else if (swapWarnActive && (ramLow || ramInBand) && t.SwapBand > 0 && swap < t.SwapWarnPct + t.SwapBand)
        {
            found.HoldAt(HealthStatus.Warn);
            found.SwapLevel = true;
            found.Notes.Add($"swap free {Down(swap)}% is within {Thresholds.Fmt(t.SwapBand)} pp of swap_warn "
                + $"({Thresholds.Fmt(t.SwapWarnPct)}%): not counted as recovered yet");
        }
    }

    // Memory PSI. avg10 decays slowly after a stall ends (about 40% to 10% in 15 s), so a rule that fires on avg10 only
    // is dropped for this sample when the stall rate of the last psi_fast_window_s (growth of the total= counter) is
    // already below that rule's threshold: the stalls have stopped. The rate never raises anything.
    private static void CheckMemoryPressure(PsiResource? psi, Thresholds t, PsiRates? psiRates, Findings found)
    {
        var fastWindow = Thresholds.Fmt(t.PsiFastWindowS);
        bool Decayed(string line, double avg10, double? rate, double limit)
        {
            if (rate is not { } r || r >= limit) return false;
            found.Notes.Add($"memory PSI {line} avg10={Up(avg10)} is still decaying, but the stall rate over the last {fastWindow} s is "
                + $"{Down(r)}% (< {Thresholds.Fmt(limit)}): not counted");
            return true;
        }

        var fullCounted = false;
        if (psi?.Full is { } full && full.Avg10 > t.PsiFullCrit && !Decayed("full", full.Avg10, psiRates?.Full, t.PsiFullCrit))
        {
            found.Raise(HealthStatus.Critical, $"memory PSI full avg10={Up(full.Avg10)} (> {Thresholds.Fmt(t.PsiFullCrit)})");
            fullCounted = true;
        }

        if (!fullCounted && psi?.Some is { } some && some.Avg10 > t.PsiSomeWarn
            && !Decayed("some", some.Avg10, psiRates?.Some, t.PsiSomeWarn))
            found.Raise(HealthStatus.Warn, $"memory PSI some avg10={Up(some.Avg10)} (> {Thresholds.Fmt(t.PsiSomeWarn)})");
    }

    // IO PSI counts waiting tasks, and a task parked in io_uring (terminals, editors, runtimes) counts as stalled even
    // while every disk is idle. So the PSI condition only counts while a block device is really congested: queue depth
    // >= io_queue_min (weighted I/O time) or utilisation >= io_busy_min (io_ticks), see Thresholds.Congested, judged on
    // the newest 10 s average ("congested now"). Utilisation alone is not enough: a parallel device (NVMe) at 30% busy
    // with a queue depth below 1 is not contended. Without disk data (unreadable diskstats, no eligible device, no
    // window yet) the PSI alone decides. This stays stateless: the history lives in the sampler.
    // Two levels: avg10 > io_full_warn (default 20) with congestion is a warning; avg10 > io_note (default 10) with
    // congestion, below the warning, is only a note (ordinary work such as a small docker run reaches ~17 for a few
    // seconds). The avg60 hold keeps a warning that is already in effect (ioWarnActive) while avg60 > io_full_warn,
    // but only while the disk is still congested now: once the gate fails the sample is calmer and the usual calm
    // samples clear the warning, so a decaying avg60 no longer bridges an idle disk. The hold never starts a warning,
    // otherwise a decaying avg60 plus a blip of background disk activity would re-arm it right after it cleared.
    private static void CheckIo(Sample sample, Thresholds t, bool ioWarnActive, Findings found)
    {
        if (sample.IoPressure?.Full is { } ioFull)
        {
            var limit = Thresholds.Fmt(t.IoFullWarn);
            var psi10 = ioFull.Avg10 > t.IoFullWarn;
            var psi60 = ioFull.Avg60 > t.IoFullWarn;
            var busy = sample.DiskBusy;
            var congestedNow = busy is null || t.Congested(busy.Max10, busy.QueueMax10);
            if (psi10 && congestedNow)
            {
                found.Raise(HealthStatus.Warn, $"IO PSI full avg10={Up(ioFull.Avg10)} (> {limit})");
                found.Io = true;
            }
            else if (ioWarnActive && psi60 && congestedNow)
            {
                found.Raise(HealthStatus.Warn, $"IO PSI full avg60={Up(ioFull.Avg60)} (> {limit}), avg10={Up(ioFull.Avg10)}");
                found.Io = true;
            }
            else if ((psi10 || psi60) && busy is not null && (psi10 || !t.Congested(busy.Max60, busy.QueueMax60)))
            {
                var label = psi10 ? $"avg10={Up(ioFull.Avg10)}" : $"avg60={Up(ioFull.Avg60)}";
                var seen = psi10 ? busy.Max10 : busy.Max60;
                var seenQueue = psi10 ? busy.QueueMax10 : busy.QueueMax60;
                // Max10 is the newest 10 s average; Max60 is the highest 10 s average of the last 60 s. Say which one the
                // figures are, since disk_busy_pct and disk_queue_depth in the payload are always the newest average.
                var window = psi10 ? "10" : "60";
                var queuePrefix = psi10 ? "" : "peak 10 s ";
                var busyPrefix = psi10 ? "" : "peak ";
                var figures = new List<string>();
                if (t.IoQueueMin > 0 && seenQueue is { } sq)
                    figures.Add($"{queuePrefix}queue {Fmt2(sq)} < {Thresholds.Fmt(t.IoQueueMin)}");
                if (t.IoBusyMin > 0)
                    figures.Add($"{busyPrefix}busy {Down(seen)}% < {Thresholds.Fmt(t.IoBusyMin)}%");
                found.Notes.Add($"IO PSI full {label} but no disk congestion in the last {window} s ({string.Join(", ", figures)}): "
                    + "not counted (io_uring waits or a finished load decaying)");
                found.IoWithoutDisk = true;
            }

            if (!found.Io && t.IoNote > 0 && ioFull.Avg10 > t.IoNote && congestedNow)
            {
                var text = $"IO PSI full avg10={Up(ioFull.Avg10)} (> {Thresholds.Fmt(t.IoNote)})";
                if (busy is not null && !t.IoGateOff)
                {
                    var figures = new List<string>();
                    if (t.IoBusyMin > 0) figures.Add($"busy {Down(busy.Max10)}%");
                    if (t.IoQueueMin > 0 && busy.QueueMax10 is { } q) figures.Add($"queue {Fmt2(q)}");
                    text += $", disk congested ({string.Join(", ", figures)})";
                }

                found.Notes.Add(text + ": heavy disk IO");
            }
        }
    }

    // As many mount points as fit into a short note, because every health answer carries the notes and a machine can have dozens
    // of volumes with long paths. The disk tool lists them all.
    private static string Names(List<string> mounts)
    {
        const int MaxLength = 120;
        var text = mounts[0];
        var named = 1;
        for (; named < mounts.Count && text.Length + mounts[named].Length < MaxLength; named++) text += ", " + mounts[named];
        return named == mounts.Count ? text : $"{text} and {mounts.Count - named} more";
    }

    private static void CheckDisks(IReadOnlyList<DiskMount> disks, Thresholds t, Findings found)
    {
        // An unmeasured disk must not pass for a healthy one. Only a note: its state is unknown, not bad.
        var hidden = disks.Where(d => !d.Visible).Select(d => d.MountPoint).ToList();
        if (hidden.Count > 0) found.Notes.Add($"disk {Names(hidden)} not checked: hidden from the service (for example by ProtectHome=yes)");
        foreach (var failed in disks.Where(d => d.Visible && d.Error is not null).GroupBy(d => d.Error, d => d.MountPoint))
        {
            var why = failed.Key == "EACCES" ? "access denied (EACCES), for example by a private directory above it" : $"statvfs failed ({failed.Key})";
            found.Notes.Add($"disk {Names(failed.ToList())} not checked: {why}");
        }

        foreach (var d in disks)
        {
            if (!d.Visible || d.Error is not null) continue;
            if (d.AvailPct is { } avail)
            {
                // A few percent of a big disk are still a lot of room, and a full backup disk stops no build.
                var little = t.DiskCritGib <= 0 || d.AvailBytes is not { } bytes || bytes < t.DiskCritGib * (1L << 30);
                if (avail < t.DiskCritPct && little && d.CanBeCritical)
                {
                    found.Raise(HealthStatus.Critical, $"disk {d.MountPoint} available {Down(avail)}% (< {Thresholds.Fmt(t.DiskCritPct)}%)");
                    found.Disk = true;
                }
                else if (avail < t.DiskWarnPct)
                {
                    found.Raise(HealthStatus.Warn, $"disk {d.MountPoint} available {Down(avail)}% (< {Thresholds.Fmt(t.DiskWarnPct)}%)");
                    found.Disk = true;
                }
            }

            if (d.InodesFreePct is { } inodes && inodes < t.InodeWarnPct)
            {
                found.Raise(HealthStatus.Warn, $"disk {d.MountPoint} inodes free {Down(inodes)}% (< {Thresholds.Fmt(t.InodeWarnPct)}%)");
                found.Disk = true;
            }
        }
    }

    // Host CPU shortage: the host-wide /proc/pressure/cpu "some" line (a "full" line, if the kernel has one, is not
    // meaningful for the host and is ignored). avg10 >= cpu_note only adds a note; avg60 >= cpu_warn (sustained, so a
    // short build burst does not flip the status) raises a warning. CPU can never be critical, so the client hooks
    // never deny because of it. A limit of 0 disables the rule; cpu_warn is 0 (off) by default, so CPU is a note only unless opted in. Per-container throttling is not part of this rule.
    private static void CheckCpu(PsiResource? pressure, Thresholds t, Findings found)
    {
        if (pressure?.Some is { } cpuSome)
        {
            if (t.CpuNote > 0 && cpuSome.Avg10 >= t.CpuNote)
                found.Notes.Add($"CPU PSI some avg10={Up(cpuSome.Avg10)} (>= {Thresholds.Fmt(t.CpuNote)}): runnable tasks are waiting for CPU");
            if (t.CpuWarn > 0 && cpuSome.Avg60 >= t.CpuWarn)
            {
                found.Raise(HealthStatus.Warn, $"CPU PSI some avg60={Up(cpuSome.Avg60)} (>= {Thresholds.Fmt(t.CpuWarn)})");
                found.Cpu = true;
            }
        }
    }

    // Watched cgroups (SYSMON_WATCH_CGROUPS): the working set (memory.current minus inactive_file) against the limit,
    // memory PSI some, and OOM kills inside the cgroup. Page cache near MemoryHigh is normal reclaim, so it never counts.
    private static void CheckWatched(IReadOnlyList<WatchedUsage> watched, Thresholds t, HealthStatus sliceActive, Findings found)
    {
        foreach (var w in watched)
        {
            if (!w.Present) continue;
            var cg = $"cgroup {w.Name}";
            CheckWorkingSet(w, cg, t, sliceActive, found);
            CheckCgroupPressure(w, cg, t, found);
            if (w.OomKillIncrease > 0)
            {
                found.Raise(HealthStatus.Warn, $"{cg}: {w.OomKillIncrease} OOM kill{(w.OomKillIncrease == 1 ? "" : "s")} inside it");
                found.Slice = true;
            }
        }
    }

    private static void CheckWorkingSet(WatchedUsage w, string cg, Thresholds t, HealthStatus sliceActive, Findings found)
    {
        if (w is { WorkingSetBytes: { } used, LimitBytes: { } limit, PctOfLimit: { } pct })
        {
            var pctMax = w.PctOfMax;
            var raised = HealthStatus.Ok;
            if (pctMax is { } pm && pm >= t.SliceCritPct)
            {
                found.Raise(HealthStatus.Critical, $"{cg} working set {Pct(pm)}% of MemoryMax ({Of(used, w.MaxBytes!.Value)})");
                raised = HealthStatus.Critical;
            }
            else if (pct >= t.SliceWarnPct)
            {
                found.Raise(HealthStatus.Warn, $"{cg} working set {Pct(pct)}% of {(w.Limit == "high" ? "MemoryHigh" : "MemoryMax")} ({Of(used, limit)})");
                raised = HealthStatus.Warn;
            }
            found.Slice |= raised != HealthStatus.Ok;
            if (raised < HealthStatus.Critical && sliceActive == HealthStatus.Critical && t.SliceBand > 0
                && pctMax is { } pb && pb >= t.SliceCritPct - t.SliceBand)
            {
                raised = HealthStatus.Critical;
                found.HoldAt(HealthStatus.Critical);
                found.Notes.Add($"{cg} working set {Pct(pb)}% of MemoryMax is within {Thresholds.Fmt(t.SliceBand)} pp of slice_crit "
                    + $"({Thresholds.Fmt(t.SliceCritPct)}%): not counted as recovered yet");
            }
            else if (raised == HealthStatus.Ok && sliceActive >= HealthStatus.Warn && t.SliceBand > 0 && pct >= t.SliceWarnPct - t.SliceBand)
            {
                raised = HealthStatus.Warn;
                found.HoldAt(HealthStatus.Warn);
                found.Notes.Add($"{cg} working set {Pct(pct)}% of {(w.Limit == "high" ? "MemoryHigh" : "MemoryMax")} is within {Thresholds.Fmt(t.SliceBand)} pp of slice_warn "
                    + $"({Thresholds.Fmt(t.SliceWarnPct)}%): not counted as recovered yet");
            }
            if (raised > found.SliceLevel) found.SliceLevel = raised;
        }
    }

    // A stalled cgroup: memory PSI full avg10 above psi_full_crit. At MemoryHigh with its swap full the kernel only
    // throttles the cgroup and never OOM-kills before MemoryMax, so this can last indefinitely. Like the host rule, a
    // decaying avg10 does not count once the stall rate since the previous monitor sample is below the threshold.
    private static void CheckCgroupPressure(WatchedUsage w, string cg, Thresholds t, Findings found)
    {
        var stalled = false;
        if (w.Psi?.Full is { } sliceFull && sliceFull.Avg10 > t.PsiFullCrit)
        {
            if (w.StallRatePct is { } sr && sr < t.PsiFullCrit)
            {
                found.Notes.Add($"{cg} memory PSI full avg10={Up(sliceFull.Avg10)} is still decaying, but the stall rate since the previous "
                    + $"sample is {Down(sr)}% (< {Thresholds.Fmt(t.PsiFullCrit)}): not counted");
            }
            else
            {
                var psiText = $"memory PSI full avg10={Up(sliceFull.Avg10)} (> {Thresholds.Fmt(t.PsiFullCrit)})";
                if (w is { Limit: "high", PctOfLimit: >= 100, WorkingSetBytes: { } over, HighBytes: { } high })
                    found.Raise(HealthStatus.Critical, $"{cg} stalled at MemoryHigh: {psiText}, working set {Of(over, high)}; "
                        + (w.MaxBytes is null ? "the kernel throttles here and does not OOM-kill there"
                            : "the kernel throttles here and does not OOM-kill until MemoryMax"));
                else
                    found.Raise(HealthStatus.Critical, $"{cg} {psiText}: stalled");
                found.Slice = true;
                stalled = true;
            }
        }

        if (!stalled && w.Psi?.Some is { } sliceSome && sliceSome.Avg10 > t.PsiSomeWarn)
        {
            found.Raise(HealthStatus.Warn, $"{cg} memory PSI some avg10={Up(sliceSome.Avg10)} (> {Thresholds.Fmt(t.PsiSomeWarn)})");
            found.Slice = true;
        }
    }

    // Reasons show one decimal, rounded away from the threshold, so the text never contradicts the rule:
    // a value below a "<" threshold is rounded down (19.95 -> 19.9, not 20.0), a value above a ">" threshold is
    // rounded up (10.04 -> 10.1, not 10.0). The inner Round strips binary noise such as 8.3 * 10 = 82.99999...
    private static string Down(double v) => One(Math.Floor(Math.Round(v * 10, 6)) / 10);

    private static string Up(double v) => One(Math.Ceiling(Math.Round(v * 10, 6)) / 10);

    // Rounded down, like Down, so the text never shows a value that looks at or above its limit.
    private static string Fmt2(double v) => (Math.Floor(Math.Round(v * 100, 6)) / 100).ToString("0.##", CultureInfo.InvariantCulture);

    // "5.1 of 5.4 GiB"; a limit below 1 GiB reads better in MiB. The percentage is rounded down like Down but drops a zero decimal.
    private static string Of(long used, long limit) => limit >= 1L << 30
        ? $"{(used / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture)} of {(limit / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture)} GiB"
        : $"{(used / (double)(1L << 20)).ToString("0", CultureInfo.InvariantCulture)} of {(limit / (double)(1L << 20)).ToString("0", CultureInfo.InvariantCulture)} MiB";

    private static string Pct(double v) => Thresholds.Fmt(Math.Floor(Math.Round(v * 10, 6)) / 10);

    private static string One(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
}
