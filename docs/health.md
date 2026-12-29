# Health assessment and thresholds

How `ok`, `warn` and `critical` are decided, and how to tune it. Overview: [README](../README.md#sysmon-mcp).

## Health assessment

| Condition | Status |
|---|---|
| RAM available < 10% (`ram_crit`) | `critical` |
| RAM available < 20% (`ram_warn`) | `warn` |
| Swap free < 15% (`swap_warn`) **and** RAM available < 40% (twice `ram_warn`), only if swap exists | `warn`. With more RAM available low swap is only a note, see *Full swap* |
| RAM available is still above `ram_warn` but has fallen at least `ram_drop_pp` (15) percentage points over the last `ram_drop_window_s` (10) seconds, and at that rate would reach `ram_warn` within `ram_drop_horizon_s` (30) seconds | `warn`, **never `critical`**. Early warning for a fast fall; below `ram_warn` the normal rule applies. `ram_drop_pp=0` disables it. See below |
| Memory PSI `full avg10` > 10 (`psi_full_crit`), unless the stall rate has already fallen below it (see *Fast PSI recovery*) | `critical` |
| Memory PSI `some avg10` > 20 (`psi_some_warn`), same exception | `warn` |
| IO PSI `full avg10` > 20 (`io_full_warn`), **and** a disk is congested (`io_queue_min` or `io_busy_min`, see below) | `warn` (never `critical`: IO stalls do not cause OOM kills). `full avg60` > 20 only **holds** a warning that `avg10` already started (and the monitor still has in effect), through short dips of `avg10` under sustained load, and only **while a disk is still congested** (the newest 10 s average); it never starts or re-arms one, so a decaying `avg60` cannot bring a cleared warning back. Once the disk is calm the warning is no longer held and the usual calm samples clear it, so a long `avg60` tail does not bridge an idle disk. A standalone `--check` has no monitor and sees only the `avg10` rule. `io_full_warn` was 10 before this version (set `io_full_warn=10` to get that threshold back, with the new gated hold) |
| IO PSI `full avg10` > 10 (`io_note`) and below the warning, **and** a disk is congested | no change of status: a note only, e.g. `IO PSI full avg10=17.1 (> 10), disk congested (busy 55.9%, queue 5.1): heavy disk IO`. Ordinary work such as `docker run hello-world` lands here. `io_note=0` disables it. Not forwarded by the client hooks (they act on `warn`/`critical` only) |
| Host CPU PSI `some avg60` >= `cpu_warn` (**off by default**, 0; opt in, e.g. `cpu_warn=90`) | `warn`, **never `critical`**. Sustained shortage only: `avg60` keeps a short build burst from flipping the status. The usual 5 calmer samples apply before it clears. Only the `some` line of the host `/proc/pressure/cpu` counts (a host `full` line, if the kernel shows one, is ignored); per-container CPU throttling (the `containers` tool's `cpu_throttled_pct`) is information only and never raises a warning or changes the status. A load average of 2.46 on 2 cores with `some avg10=84` used to report `ok` with no hint; it now gets the note below |
| A disk's `avail_pct` < 5 (`disk_crit`), less than 5 GiB available (`disk_crit_gib`), **and** the disk is one that work depends on ([list](#disks-that-can-be-critical)) | `critical` |
| A disk's `avail_pct` < 10 (`disk_warn`), otherwise | `warn` |
| A disk's `inodes_free_pct` < 10 (`inode_warn`) | `warn` (no check where the filesystem reports no inodes, e.g. btrfs) |

**Full swap.** Linux leaves pages in swap that nobody needs, so swap can stay full for a long time on a machine with plenty of
free RAM. Measured with 0.11.2: 88.5% of the RAM available and 8.2% of the swap free (the memory of a sleeping process) gave a
lasting `warn`. Free swap below `swap_warn` therefore counts only while RAM available is below twice `ram_warn` (40% by default).
Otherwise the status does not change and a note says so: `swap free 8.2% (< 15%) but RAM available 88.5% (>= 40%): not counted`.
The limit follows `ram_warn` and has no key of its own. With `ram_warn` above 50 it is above 100%, so low swap always counts.
With `ram_warn=0` low swap counts whatever the RAM.

**Fast RAM fall.** Reason: `RAM available 41.7% falling 2.3 pp/s (−23 pp in 10 s), reaches 20% in ~10 s`, with its own advice
(`RAM is falling fast: reduce parallel containers/jobs and do not start memory-heavy work until it levels off`) in the
memory position of the advice order; a status held by this rule keeps that advice. The monitor remembers (time, RAM %) of the last
`ram_drop_window_s` seconds and compares the current sample with the oldest one that is at most the window old; the
rate is the drop over that real age (timestamps, not sample counts, so `SYSMON_INTERVAL_MS` can be anything; with
less than half the window of history the rule is silent). While the rule fires the sample is not calmer, so the 5-calmer-samples
hysteresis keeps the warning through the fall, and an IO warning clearing in the middle of it does not give `ok`.
A slow rise in usage (a build taking 90% to 78% in 20 s, 0.6 pp/s) does not fire. `peaks` reports the largest drop seen as
`max_ram_drop_pp` (over `ram_drop_window_s`).
Measured on a 2-vCPU / 7.9 GiB VM at 1 s sampling: free RAM fell from 87% to 20% in 29 s (about 2.3 pp/s, 180 MiB/s).
`health` still said `ok` at 41.7% (an IO warning had just cleared) and said `warn` only 10 s later at 19.8%, about 10 s
before earlyoom (5%) would have acted. In a second run RAM fell from 72% to 13% in 28 s, with only 1 s between `warn`
and `critical`. With this rule the first `warn` comes about 6 to 7 s into the fall, at about 70% free.

**Fast PSI recovery.** `avg10` decays slowly after the stalls have stopped (about 40% to 10% in 15 s), so a status that only
follows the averages stays `critical` (and the pre hook keeps denying heavy commands) long after the memory hog is gone.
Measured: in the sandbox a kernel kill with RAM already 95% free left about 20 s of needless `critical` and 10 hook denies; on
the VM (v0.5.0 pressure run) the last kill was at 08:58:33 and the status went `critical` to `warn` only at 08:59:04, 31 s later,
with RAM 89.7% free. The monitor therefore also remembers the `total=` counters (microseconds, monotonic) of `/proc/pressure/memory`
for `psi_fast_window_s` (default 2) seconds and computes the stall rate, growth of `total` divided by elapsed time, as a percentage.
It is used **only to clear, never to raise**: when a memory PSI rule would fire on `avg10`, but the rate of that line (`some` for
`psi_some_warn`, `full` for `psi_full_crit`) is below the rule's threshold, that condition does not count for the sample, and a note says
so: `memory PSI full avg10=18.2 is still decaying, but the stall rate over the last 2 s is 0.3% (< 10): not counted`. RAM, swap, the fast-fall
rule, the bands, IO, CPU and disk rules are unchanged, and RAM below `ram_crit` still holds `critical`. The usual 5 calmer samples still
apply, so the recovery after a kill takes about 5 to 7 s instead of 20 to 30 s. A counter that goes backwards (reset) or a missing total
leaves the line silent (the plain `avg10` rule applies), as does `psi_fast_window_s=0`. The `health` tool's fresh sample reads the same
history (read-only), so `health` and the monitor agree; `--check` has no history and uses `avg10` only.

**Band.** Once `warn` (or `critical`) is in effect because RAM is below `ram_warn` (or `ram_crit`), a sample only counts as
calmer when RAM available is at least the threshold plus `ram_band` (2 pp); likewise swap free against `swap_warn` plus
`swap_band` (2 pp). The RAM limit of the swap rule (twice `ram_warn`) has the band `ram_band` too: while a swap warning is in
effect, RAM must reach that limit plus the band (42%) before low swap stops counting. From there on neither band holds the
swap warning. Inside the band the raw status stays honest (`ok` or `warn`) and a note says so, but the status is held
and the calm count does not advance. This stops flapping around a threshold (measured in a sandbox: 19.9% warn, 21.0% ok for one second,
then warn again, which gave the hook's warn context twice). A band of 0 restores the old behaviour. The band never starts a warning. Watched
cgroups have a band of their own, `slice_band` (see [Watching the agent slice](#watching-the-agent-slice)); no other rule has one.

**CPU pressure.** Host CPU PSI `some avg10` >= 50 (`cpu_note`) adds a note to `notes` and never changes the status, for
example `CPU PSI some avg10=84.0 (>= 50): runnable tasks are waiting for CPU`. By default CPU is **a note only**. If you opt in
with `cpu_warn` (for example `SYSMON_THRESHOLDS=cpu_warn=90`), a sustained shortage, `some avg60` >= `cpu_warn`, gives `warn` with the reason `CPU PSI some avg60=72.3 (>= 90)` (with `cpu_warn=90`) and the advice `reduce parallel CPU-heavy
work (make -j, test workers, parallel builds)`. CPU can only ever reach `warn`, even at 100%, so the client hooks (which
deny only at `critical`) never deny because of CPU; at most a CPU warn adds context text. The CPU advice joins the
other advice lines in the order memory, RAM fall, IO, disk, CPU, and a status held by a CPU warning carries the CPU advice. Setting
a key to 0 disables that rule (`cpu_warn` is 0 by default).

Why `cpu_warn` is off by default. Measured on a 2-vCPU VM running `dotnet build` and `dotnet test` in a container: host
CPU PSI `some avg10` stays at 88-94% during a normal build (both cores saturated, container CPU 197-198%), and `avg60`
follows it (about 63% after 1 minute and 86% after 2 minutes of sustained load). A single build and test (64 s) peaked at
`avg10` 80.7% / `avg60` 38.4%; three back-to-back builds and tests (about 100 s of load) peaked at `avg10` 94.5% /
`avg60` 67.0%, still rising when the load ended (time spent in warn with `cpu_warn=50`: 62 s; with 65: 16 s; with 80:
0 s). On a small host CPU PSI cannot tell a healthy, saturated build from an overload, and any fixed `avg60` limit only
delays a routine warning during long builds. So CPU is a note unless you opt in.

**IO pressure only counts while a disk is congested.** PSI counts every task that waits for I/O as stalled, and a task
parked in `io_uring` (terminals such as Ghostty, editors, runtimes) counts too, even when no disk does any work. That
once kept `health` at `warn` on an idle laptop (`IO PSI full avg10=90.9`, disks idle). So the IO rows above raise the
warning only if a block device is congested: its average queue depth is at least `io_queue_min` (default 1) **or** its
utilisation is at least `io_busy_min` percent (default 80).

Why not utilisation alone: `io_ticks` only says that at least one request was in flight. A parallel device such as an
NVMe SSD is 30% "busy" under a modest read (a container reading ~14 MiB/s) while its queue depth stays below 1, so it
is nowhere near congested; with a utilisation limit of 20% ordinary desktop activity kept `health` at `warn` on a host
whose IO PSI sits at ~90 permanently because of `io_uring` waiters. The queue depth (requests in flight on average)
tells contention apart; very high utilisation still counts for devices without a meaningful queue (a single spinning
disk or a slow SD card at 100% with a queue of 0.9 is saturated).

- Utilisation is the delta of `io_ticks` (milliseconds with I/O in flight, `/proc/diskstats` field 10, whitespace
  token 12) divided by the elapsed wall time, per device, clamped to 0..100. The average queue depth is the delta of
  the weighted time spent doing I/Os (field 11, token 13: the sum over requests of their time in flight) divided by the
  wall time (not clamped: 1.0 is one request in flight all the time). For both the **maximum** over the eligible
  devices is used and a counter that went backwards is skipped (`null` for that device). Only **bottom-layer whole
  disks** count: the names that exist in `/sys/block` (no partitions), minus `zram*`, `loop*` and `ram*`, minus every
  stacked device, i.e. one whose `/sys/block/NAME/slaves` is not empty (`dm-*` such as dm-crypt and LVM, `md*`); their
  physical members stay. A `slaves` directory that is missing or unreadable keeps the device. Why: a stacked device
  shows its own latency (dm-crypt queues many requests that complete within milliseconds) without the physical disk
  being congested, while real contention always shows on the device underneath.
- **Time-averaged, like PSI `avg10` itself.** The monitor keeps the raw `diskstats` counters of the last ~70 s. At each
  tick the congestion figures are the averages over the last ~10 s: delta(counter) / delta(wall time) between now and
  the newest observation at least 10 s old (with less history, the oldest one that is at least 3 s old, and in the very
  first seconds after start the newest 1 s window, which has low confidence). So a 0.2 s burst at queue 6 averages to
  about 0.1 and does not count, while sustained load stays well above the limits. `disk_busy_pct` and
  `disk_queue_depth` report these averages, and `disk_window_s` the window length behind them.
- The `avg10` rule, the `io_note` note and the `avg60` hold all need congestion in the newest 10 s average ("congested
  now"). The hold (only for an IO warning already in effect) used to look back over the last 60 s of congestion; it no
  longer does, because that bridged an idle disk: once the gate fails and `avg10` is not over `io_full_warn`, the sample
  counts as calmer and the usual calm samples clear the warning. A machine whose only pressure is io_uring never has a
  congested window and never warns or notes.
- `health` and `--check` reuse a monitor observation younger than 3 s (so they report the monitor's 10 s averages).
  When the monitor's last observation is older (a long `SYSMON_INTERVAL_MS`, a tick delayed by load) `health` reads once and
  averages from the monitor's observations to now, so it never waits; `disk_window_s` shows the window. Without a monitor (a
  standalone `--check`) they read twice, **2 s** apart, and report that window.
  A standalone `--check` therefore has weaker burst filtering than the running monitor: a flush burst that falls into
  its 2 s window can still look congested.
- When the PSI condition holds but no disk is congested, status is not raised: `io_psi_without_disk_activity` is `true`
  (the name is kept for compatibility, it now means "IO PSI over the threshold but no disk congestion") and `notes`
  says `IO PSI full avg10=91.1 but no disk congestion in the last 10 s (queue 0.4 < 1, busy 30.0% < 80%): not counted (io_uring waits or a finished load decaying)`.
  An avg60 note reports the peak 10 s figures of the last 60 s, while `disk_busy_pct` and `disk_queue_depth` are the
  current 10 s averages, so they can differ.
- **What the flag looks at.** `io_psi_without_disk_activity` is about IO PSI **full**, not `some`: the rules use
  `psi_io.full.avg10` (and `psi_io.full.avg60` for the hold), and `some` plays no part. The flag is `true` only when
  `full avg10` (or `full avg60`, if `avg10` is not over) is above `io_full_warn` (20) **and** no disk is congested, i.e.
  `disk_queue_depth` is below `io_queue_min` (default 1) **and** `disk_busy_pct` is below `io_busy_min` (default 80).
  A disk is congested if either figure reaches its limit (both are 10 s averages). In that case `status` stays as the
  other rules left it and only a line is added to `notes`. The flag is `false` when IO PSI full is not over the
  threshold, when a disk is congested (then `status` is `warn`), and when there is no disk data (`disk_busy_pct` is
  `null`). So `psi_io.some.avg10` of 10 to 37% together with `disk_busy_pct` of 2 to 4% and the flag `false` is
  normal: `some` is not looked at, and `full` was below `io_full_warn`, so the flag has nothing to say.
- If `/proc/diskstats` cannot be read, there is no eligible device, or no window has been measured yet, the PSI alone
  decides, as before (nothing is suppressed silently; `disk_busy_pct` and `disk_queue_depth` are `null`).
- `io_queue_min=0` disables the queue criterion and `io_busy_min=0` the utilisation criterion (a limit of 0 means "not
  used", not "always true"); with **both** at 0 the gate is off and the IO PSI alone decides.
- Measured on a laptop with NVMe under dm-crypt (a real `io_uring` host, IO PSI ~90): idle 0.0 to 0.7% busy, queue
  0.00 to 0.05; `dd oflag=direct` 100 to 300 MiB bursts 1 to 4% busy, queue 0.02 to 0.5; 8 parallel direct 4 KiB
  writers 57% busy and queue 3.4 on the NVMe (96% and 12 on the dm-crypt device above it). A buffered burst flushed at
  once (`dd conv=fsync`, 300 MiB) gave the dm-crypt device a queue of about 1 to 2.6 over a 3 s window while the NVMe
  stayed at 0.06 to 0.08: that is why only the bottom layer is used.
  With the 10 s averaging on the running monitor (published binary, same machine): a 300 MiB `conv=fsync` flush
  showed at most 1.2% busy and queue 0.05 (status stayed `ok`); 8 parallel direct 4 KiB writers reached 29% busy and a
  10 s average queue of 1.1 (`warn` after about 10 s) and the 10 s figures fell back below 0.5 within ~10 s of the
  load stopping. A standalone `--check` right after a flush (2 s window) showed 1% busy and queue 0.05.
- **Why `io_full_warn` is 20 and there is an `io_note`.** Measured on a 2 vCPU / 7.9 GiB VM with an independent 1 s
  collector, the old limit of 10 warned for ordinary work and lingered. `docker run --rm hello-world` (image local) gave
  a 15 s warning (IO PSI `full avg10` 17.1); it is now a note only. In an 11-minute mixed test the IO warning lasted
  102 s with the old rule; the condition `avg10` > 20 with a congested disk held for 18 s, only during real heavy writes
  (an image pull: `avg10` 37, disk 97% busy, queue 76; stopping 5 containers at once). Building and testing this
  repository back to back was in warning for 244 of 267 s, the `avg10` > 20 rule with the gate would give about 50 s
  instead of 85 s. The cooldown was slow as well: with the disk already at 2 to 5% busy and queue ~0 the warning stayed
  11 s (decay of `avg10` plus the calm samples), in a sandbox run 73 s after a build ended because of the `avg60` hold,
  and in a real build the `avg60` hold bridged a 33 s quiet gap (disk 0 to 3%). The hold now ends as soon as the disk is
  no longer congested.

The comparisons are strict (`>` for PSI, `<` for RAM, swap and disks). The status is the worst of all matching rows.
Reasons show one decimal rounded away from the limit, so the text never contradicts the rule (for example
`disk /usr/local available 4.9% (< 5%)` for 4.96). Disk rules look only at the filesystems of the `disk` tool
that are `visible` and have no `error`. The others cannot be measured and never change the status, but `notes` names them:

- `disk /home not checked: hidden from the service (for example by ProtectHome=yes)`: `visible: false` in the `disk` tool.
- `disk /home/alice/work not checked: access denied (EACCES), for example by a private directory above it`: a disk mounted below a
  home directory with mode 0750 or 0700. To have it checked, the service needs the search permission on that directory, for example
  with `chmod o+x /home/alice`, which lets every user pass through it.
- `disk /srv not checked: statvfs failed (EIO)`: another error.

If it does not matter, put the mount on the [exclusion list](#disk-exclusion). A long list is cut (`... and 12 more`).
Each disk is checked on its own and named in the reason.

For a status other than `ok`, the last reasons are advice lines, one per category that raised, in this order:
memory (*"reduce parallel containers/jobs"*),
IO (*"reduce parallel disk-heavy work (image pulls, layer extraction, builds)"*) and disk (*"free disk space before
starting builds; ask the user before pruning images, volumes or build caches"*). While the monitor holds a status
that the fresh sample no longer raises, the advice is that of the category that raised it (memory, IO or disk); the
memory advice only stands in when the cause is unknown. The memory thresholds fire **before**
earlyoom does.

**Disk data freshness.** Reading mountinfo and calling `statvfs` for every filesystem costs more than a 1 s tick, so
the monitor loop refreshes its disk list at most every 10 s (the IO pressure and memory are read every tick). Every
`health` call, read of `sysmon://health` and `--check` reads the disks fresh.

**Worse of fresh sample and monitor state.** Every `health` call (and every read of `sysmon://health`) takes a
fresh sample. The reported `status` is the worse of that sample and the monitor's hysteresis-held status. If the
monitor holds a worse status, a reason `recovering: status held at <status> until 5 calmer samples` is added.
`fresh_status` and `monitor_status` show both inputs (`monitor_status` is `null` outside server mode). Push
notifications carry the monitor's (held) status.

**A held status can end between a hook message and the next `health` call.** The hysteresis keeps a non-ok status until
5 consecutive calmer samples (one per second by default, `SYSMON_INTERVAL_MS`). A client hook can therefore print
`recovering: status held at warn until 5 calmer samples`, and a `health` call a few seconds later can return `ok`: the
hold ran out in between. This is expected and not two clocks. The hooks call the `health` tool of the running service,
so both read the same monitor state (`fresh_status` and `monitor_status`, see above).

Data sources: `/proc/meminfo`, `/proc/pressure/*`, `/sys/block/zram*/{mm_stat,disksize}`, `/proc/loadavg`,
`/proc/<pid>/{status,cgroup,comm}`, `/etc/passwd` (user names of kill victims), `/proc/vmstat` (`oom_kill`), `/sys/fs/cgroup/**` (containers; `memory.max` of the cgroup of a kernel memcg kill), the journal directories (`/run/log/journal`, `/var/log/journal`: whether a journal exists), `/proc/{1,self}/mountinfo` and `statvfs(3)` (disk), `systemctl is-active earlyoom`,
`journalctl -u earlyoom`, `journalctl -k`. A missing or unreadable source is not an error: the value is `null` or empty. If
`/proc/meminfo` is unreadable the reasons say `meminfo unavailable`. No root is needed.

**No pressure data.** Some kernels have PSI switched off, for example the one of RHEL 8 by default. The rules for memory, IO and CPU
pressure then cannot work; RAM, swap and disks are still checked. The status does not change, but every answer has the note
`memory, IO and CPU pressure not checked: the kernel gives no PSI`, and the service logs one `warn` at the start. The kernel parameter
`psi=1` switches PSI on, if the kernel has it built in.

## Threshold tuning

`SYSMON_THRESHOLDS` is a comma-separated list of `key=value` items. All values are percentages (0..100, decimals
allowed). Spaces around items, keys and values are ignored.

| Key | Default | Meaning |
|---|---|---|
| `ram_warn` | 20 | `warn` when RAM available is below this. Twice this value is the RAM limit of `swap_warn` |
| `ram_crit` | 10 | `critical` when RAM available is below this |
| `swap_warn` | 15 | `warn` when swap free is below this and RAM available is below twice `ram_warn`; with more RAM available only a note |
| `psi_some_warn` | 20 | `warn` when memory PSI `some avg10` is above this |
| `psi_full_crit` | 10 | `critical` when memory PSI `full avg10` is above this, for the host and for each watched cgroup (a stalled cgroup, see [Watching the agent slice](#watching-the-agent-slice)) |
| `io_full_warn` | 20 | `warn` when IO PSI `full avg10` is above this and a disk is congested; `full avg60` above it keeps such a warning while the disk is still congested (warn only). Changed from 10 in 0.5.0; `io_full_warn=10` restores the old limit |
| `io_note` | 10 | Add a note (no status change) when IO PSI `full avg10` is above this, below `io_full_warn`, and a disk is congested; 0 disables the note. Not shown for the same sample as an IO warning, so a value at or above `io_full_warn` never shows |
| `io_busy_min` | 80 | IO PSI counts while a block device is at least this percent busy (utilisation, `io_ticks`); 0 disables this criterion |
| `io_queue_min` | 1 | IO PSI counts while a block device's average queue depth is at least this (decimals allowed, 0..1000); 0 disables this criterion. Both at 0 turn the IO gate off |
| `cpu_note` | 50 | Add a note when host CPU PSI `some avg10` is at or above this; 0 disables the note. Never changes the status |
| `cpu_warn` | 0 (off) | Opt-in: `warn` when host CPU PSI `some avg60` is at or above this; 0 disables the rule (the default, see [CPU pressure](#health-assessment)). Never `critical` |
| `ram_drop_pp` | 15 | Fast-fall rule: `warn` when RAM available fell at least this many percentage points over the window and would reach `ram_warn` within the horizon; 0 disables it, and so does `ram_warn=0`. Never `critical` |
| `ram_drop_window_s` | 10 | The window of the fast-fall rule in seconds (1..300) |
| `ram_drop_horizon_s` | 30 | Warn only if, at the current rate, RAM would reach `ram_warn` within this many seconds (1..3600) |
| `psi_fast_window_s` | 2 | Window in seconds of the memory PSI stall rate that clears a memory PSI condition `avg10` still shows after the stalls stopped (0..60); 0 disables it |
| `ram_band` | 2 | Percentage points above `ram_warn`/`ram_crit` that RAM must reach before a RAM warning or critical counts as calmer (0..50); 0 disables the band. Also applies to the RAM limit of `swap_warn` |
| `swap_band` | 2 | The same for `swap_warn` (0..50) |
| `slice_warn` | 90 | `warn` when a watched cgroup's working set is at least this percentage of its limit (`memory.high`, else `memory.max`); must be below 100 |
| `slice_crit` | 95 | `critical` when the working set is at least this percentage of `memory.max` (only if that is a number); at most 100, and not below `slice_warn` (else both reset to the defaults) |
| `slice_band` | 2 | Percentage points below `slice_warn`/`slice_crit` that the working set must fall before a slice warning or critical counts as calmer (0..50); 0 disables the band |
| `disk_warn` | 10 | `warn` when a visible disk's `avail_pct` is below this |
| `disk_crit` | 5 | `critical` when a visible disk's `avail_pct` is below this, `disk_crit_gib` agrees and the disk [can be critical](#disks-that-can-be-critical) |
| `disk_crit_gib` | 5 | A disk is `critical` only when it also has less than this many GiB available (0..100000); 0 turns this off, so the percentage decides alone |
| `inode_warn` | 10 | `warn` when a visible disk's `inodes_free_pct` is below this |

Parse rules (`Thresholds.Parse`). It never fails hard: a bad item is skipped, keeps that key's default and adds a
warning.

- An item without `=`, an unknown key, a value that is not a finite number, or a value outside 0..100 (0..1000 for `io_queue_min`, 1..300 for `ram_drop_window_s`, 1..3600 for `ram_drop_horizon_s`, 0..50 for the bands (`ram_band`, `swap_band`, `slice_band`), 0..60 for `psi_fast_window_s`, 0..100000 for `disk_crit_gib`) is skipped.
- If the final `ram_crit` is not below `ram_warn`, **both** RAM values reset to their defaults. The same holds for
  `disk_crit` and `disk_warn`. A warn limit of 0 is off and not part of this check.
- In server mode the warnings are logged once at start (`level=warn msg=configuration detail=...`). With `--check`
  they are printed to stderr. A bad `SYSMON_THRESHOLDS` never stops the server and never gives exit code 2.

**Switching rules off.** 0 switches off `ram_warn`, `ram_crit`, `swap_warn`, `disk_warn`, `disk_crit` and `inode_warn`, each on its own:
`disk_warn=0,disk_crit=0` turns the free space rule off, `disk_warn=0` alone leaves only `critical`. Without `ram_warn` there is
no fast-fall warning either, and `swap_warn` counts whatever the RAM. The PSI limits `psi_some_warn`, `psi_full_crit` and `io_full_warn` work the other way round: 100
switches them off and 0 is the strictest value.

Choosing values: earlyoom with `-m 5 -s 10` acts below 5% available RAM and below 10% free swap. Keep `ram_crit`
clearly above 5 (the agent needs time to react: the default leaves 5 points) and `swap_warn` above 10. A higher
`ram_warn` also lets low swap count earlier: with `ram_warn=30` from 60% available RAM down. A smaller
VM has fewer MiB per percent, so give it a bigger margin. Example for a 4 GB VM that should warn earlier:

```bash
SYSMON_THRESHOLDS=ram_warn=30,ram_crit=15,swap_warn=25,psi_some_warn=15,psi_full_crit=5,io_full_warn=8,io_note=5,disk_warn=15,disk_crit=7,disk_crit_gib=5,inode_warn=10,io_busy_min=80,io_queue_min=1,cpu_note=50,cpu_warn=0,ram_drop_pp=15,ram_drop_window_s=10,ram_drop_horizon_s=30,ram_band=2,swap_band=2,psi_fast_window_s=2,slice_warn=90,slice_crit=95,slice_band=2
```

Check the effect without running a server: `SYSMON_THRESHOLDS=ram_warn=99,ram_crit=98 sysmon-mcp --check`
(RAM below 98% available is critical, so the exit code is 1 on most machines).

## Watching the agent slice

With rootless Docker the agent user runs its agents **and** its containers inside its own user slice, and root caps that
slice with a drop-in:

```ini
# /etc/systemd/system/user-1001.slice.d/50-limits.conf
[Slice]
MemoryMax=6G
MemoryHigh=infinity
MemorySwapMax=2500M
```

The kernel then reclaims, swaps and finally OOM-kills **inside the slice** long before the host runs low, and earlyoom does
not act there. `SYSMON_WATCH_CGROUPS=user-1001.slice` makes the monitor watch that budget next to the host. Per tick it reads
`memory.current`, `memory.high`, `memory.max`, `memory.swap.*`, `memory.events`, `memory.stat` and `memory.pressure` of every
watched cgroup (all optional; a cgroup that does not exist yet, for example before the user logs in, reports `present: false`
and is not an error).

> **Warning: do not set `MemoryHigh` close to `MemoryMax`.** With `MemoryHigh` set and the slice's swap full, the kernel
> does not OOM-kill at `MemoryHigh`; it throttles every task in the slice (`memory.events` `high` keeps growing, memory PSI
> `full` goes to ~100) and keeps doing so **indefinitely**, until `MemoryMax` is reached, which a throttled slice often never
> does. The agents inside the slice stall as well. A real case: `MemoryHigh=3G`, `MemoryMax=3.5G`, `MemorySwapMax=1G`; the
> slice sat at 94.9% of `MemoryMax` for 12 minutes, no kill happened. Prefer setting **only `MemoryMax`**
> (`MemoryHigh=infinity`), so the kernel OOM-kills promptly at the limit; sysmon reports such kernel kills and the hook
> explains them. If you want `MemoryHigh` as an early brake, keep it well below `MemoryMax` and give the slice enough
> `MemorySwapMax`. To change a running system:
>
> ```sh
> sudo systemctl set-property user-1001.slice MemoryMax=6G MemoryHigh=infinity
> ```
>
> sysmon now raises `critical` for such a stall (the **Rules** below).

- **Working set.** All percentages and thresholds use `memory.current` minus `inactive_file` (clamped at 0), like Docker and the
  kubelet: page cache near `MemoryHigh` is normal reclaim, not a problem. `health.watched` also reports `memory_current_mib`.
- **Limit.** `memory.high` if it is a number, else `memory.max`; if both are `max` there is no percentage and no limit rule
  (the PSI rule still applies).
- **Rules.** `warn` at `slice_warn` (90) percent of the limit; `critical` at `slice_crit` (95) percent of `memory.max`; `warn`
  when the cgroup's memory PSI `some avg10` is over `psi_some_warn`; `warn` for a tick in which `memory.events` `oom_kill` grew
  (the status then holds for the usual 5 calmer samples). `critical` also when the cgroup's memory PSI `full avg10` is over
  `psi_full_crit` (10): the cgroup is stalled, typically throttled at `MemoryHigh` with its swap full, where the kernel does
  not OOM-kill. Like the host rule it is not counted once the stall rate since the previous monitor sample (growth of the
  cgroup's `memory.pressure` `full` `total=`, `watched[].stall_rate_pct`, capped at 100, `null` when unknown) is below `psi_full_crit`; a note
  says so. Only the monitor's sample measures the rate; a `health` tool call between two ticks reuses the monitor's last
  rate while it is at most 5 s old (like the host rule with `psi_fast_window_s`), so it cannot report a stall the monitor has
  already seen end. Without a fresh monitor rate, avg10 decides. A `some` stall alone stays a `warn`. `slice_band` works like `ram_band`: a held level releases only once
  the working set is that many points below its threshold.
- **Reasons** name the cgroup (its last path segment) and the limit, for example
  `cgroup user-1001.slice working set 93% of MemoryHigh (5.0 of 5.4 GiB)`,
  `cgroup user-1001.slice working set 96% of MemoryMax (5.8 of 6.0 GiB)`,
  `cgroup user-1001.slice memory PSI some avg10=34.0 (> 20)`, `cgroup user-1001.slice: 1 OOM kill inside it`,
  `cgroup user-1001.slice memory PSI full avg10=99.0 (> 10): stalled` and, when the working set is at or above `MemoryHigh`,
  `cgroup user-1001.slice stalled at MemoryHigh: memory PSI full avg10=99.0 (> 10), working set 3.3 of 3.0 GiB; the kernel
  throttles here and does not OOM-kill until MemoryMax`. The advice is to
  reduce parallel containers/jobs inside that cgroup, because the kernel OOM-kills there at `MemoryMax` and earlyoom does not.
- **Hooks** use the effective status, so a critical slice denies heavy commands even when the host itself is fine, which is
  the intent. The kernel kill itself is followed through `journalctl -k` as before (`killer: "kernel"`, `constraint: "memcg"`,
  `memcg`, `memory_max_mib` in the `earlyoom` tool) and explained by the post hook.
- `peaks.watched` has the maxima over the window; event snapshots (`events` tool) carry a compact `watched` list (`name`,
  `working_set_mib`, `pct_of_limit`). `--check` reads `SYSMON_WATCH_CGROUPS` too.

Rootless container cgroups (`/user.slice/user-1001.slice/user@1001.service/.../docker-<id>.scope`) are found by the
`containers` tool at that depth.

## Disks that can be critical

At `critical` the hooks refuse builds, tests and containers. A full backup disk is no reason for that, so only disks that the system or
the usual work depends on can become `critical`. The others stay at `warn`.

- Default: `/`, `/home`, `/home/*`, `/root`, `/tmp`, `/var`, `/var/*`, `/usr`, `/usr/*`, `/opt`, `/srv`.
- `SYSMON_DISK_CRITICAL` is a comma-separated list of mount points and **replaces** the default when set, with the same patterns as the
  [exclusion list](#disk-exclusion). If agents work on a disk mounted elsewhere, such as `/data`, add it. With an empty value no
  disk is ever `critical`.
- A disk with several mount points counts if any of them matches: on Kairos the disk at `/usr/local` also holds `/home`.
- When only a disk makes the status `critical`, the hook says to free space instead of to wait.

```
SYSMON_DISK_CRITICAL=/,/home,/home/*,/root,/tmp,/var,/var/*,/usr,/usr/*,/opt,/srv,/data   # the default plus /data
```

## Disk exclusion

Small system partitions are irrelevant for the workload but always have the least free space: on a Kairos VM the 55 MiB
`/oem` partition was the `min_disk_mount` in every `peaks` result and would dominate the disk rule of `health`. Mounts on
the exclusion list are ignored by the disk rule of `health` (disk-low warn/critical, inode warning and their reasons), by
`min_disk_avail_pct` / `min_disk_mount` and `min_docker_data_avail_pct` of `peaks`, and by the `disks` array of `health`.
The `disk` tool is the full inventory: it still lists every mount, with `excluded: true` on the filtered ones.

- Default: `/oem`, `/boot`, `/boot/efi` and everything below `/boot/efi`.
- `SYSMON_DISK_EXCLUDE` is a comma-separated list of absolute mount points and **replaces** the default when set. An empty
  value excludes nothing.
- An entry matches the mount point exactly (a trailing `/` is ignored, so `/data/` is `/data`). An entry ending in `/*`
  matches everything below that directory but not the directory itself (`/mnt/*`). There are no other wildcards.
- Entries that are not absolute paths are a configuration error (exit 2). `--check` honours the variable too (a bad value
  is reported on stderr and the default is used).
- `min_docker_data_avail_pct` in `peaks` is the minimum over the window of the mount with `docker_data: true`, so the
  disk that holds the container images is watched separately from the overall minimum. If that mount is itself excluded,
  it is `null`.

```
SYSMON_DISK_EXCLUDE=/oem,/boot,/boot/efi,/boot/efi/*,/mnt/scratch   # the default plus one more mount
SYSMON_DISK_EXCLUDE=                                          # exclude nothing
```
