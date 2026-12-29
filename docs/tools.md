# Tools and event history

Every tool of the server and its fields. Overview: [README](../README.md#tools).

## Tool reference

**Tools** (all read-only: `readOnlyHint`). Results are JSON in `text` content, plus `structuredContent` for the
modern era and legacy `2025-06-18`/`2025-11-25`. A failing tool returns `isError: true`, never a crash.

**Short by default.** What a tool returns lands in the agent's context, so `health`, `containers` and `events` return only
what is needed for a decision and leave out null and empty fields. `detail: true` returns every field in the table below;
the names are the same in both forms, and an output schema only requires the fields that are always there.

| Tool | Default result |
|---|---|
| `health` (also the `sysmon://health` resource) | `status`, `reasons`, `notes`, `memory` (`ram_available_mib`, `ram_available_pct`, `swap_free_pct`), `last_kill_at`, `watched` (`name`, `working_set_mib`, `pct_of_limit` of the cgroups that exist) |
| `containers` | `containers_total`, `note` and per row `id`, `kind` (unless `container`), `main_process`, `memory_current_mib`, `memory_anon_mib` (without the page cache), `memory_max_mib` (missing: unlimited or unknown), `cpu_pct`, `oom_kills` (if any), and with `sort: "io"` the IO rates |
| `events` | per event `at`, `kind`, `from`, `to`, `reasons`, the main fields of `kill` and `service`, and `snapshot` with `ram_available_pct` and `swap_free_pct`; `persistent` only when `false`, `dropped_total` only when not 0 |

`--check` always prints every field of `health`.

**Descriptions on request.** `tools/list` has one or two sentences per tool. `describe {"tool":"health"}` returns the full
explanation of its fields and rules.

**Fewer tools.** `SYSMON_TOOLS=health,containers,earlyoom` lists only these tools (and `describe`): is work safe to start,
what uses the machine, why did something die. The others can still be called by name, which the client hooks and scripts
rely on; it is no access control. The setting holds for all clients of a service. Keep `health` in the list, because the
server's instructions tell the agent to call it.

An agent whose client runs the [hooks](hooks.md) gets warnings, denials and kill explanations without any MCP registration,
which costs no context at all while the status is `ok`.

All fields (with `detail: true` where it exists):

| Tool | Args | Returns |
|---|---|---|
| `health` | `detail` (default false) | `status` (`ok`/`warn`/`critical`), `fresh_status`, `monitor_status`, `reasons`, `memory`, `psi_memory`, `psi_memory_some_rate_pct` / `psi_memory_full_rate_pct` (stall rate of the memory PSI lines over the last `psi_fast_window_s`, in percent of wall time; `null` without enough history, without totals, in `--check`, or with the window off), `psi_io`, `psi_cpu` (host `/proc/pressure/cpu`, `null` if unreadable), `notes` (informational lines that never change the status), `disk_busy_pct` (utilisation 0..100 of the busiest bottom-layer block device, average over the last 10 s or the standalone sample window, `null` without data), `disk_queue_depth` (average queue depth of the deepest block device, 2 decimals, `null` without data), `disk_window_s` (length in seconds of the window behind both), `io_psi_without_disk_activity` (`true` when IO PSI is over the threshold but no disk is congested, see below; the name is kept for compatibility), `watched` (one object per cgroup in `SYSMON_WATCH_CGROUPS`, `[]` by default, see [Watching the agent slice](health.md#watching-the-agent-slice): `cgroup`, `name`, `present`, `memory_current_mib`, `working_set_mib`, `memory_anon_mib`, `memory_file_mib`, `memory_high_mib` and `memory_max_mib` (`null` = max), `swap_current_mib`, `swap_max_mib`, `limit` (`high`, `max` or `null`), `pct_of_limit`, `events` (`high`, `max`, `oom`, `oom_kill`), `psi_memory` (`some_avg10`, `full_avg10`), `stall_rate_pct` (stall rate of its memory PSI full line since the previous monitor sample, 0..100, `null` when unknown; a tool call reports the monitor's last rate if it is at most 5 s old, it never measures one itself); a cgroup that does not exist yet has `present: false` and nulls), `disks` (visible, non-excluded disks only, see [Disk exclusion](health.md#disk-exclusion): `mount`, `avail_pct`, `avail_mib`, `inodes_free_pct`, `docker_data`), `server_rss_mib` / `server_rss_peak_mib` (VmRSS and VmHWM of the server process itself, in MiB, `null` if `/proc/self/status` is unreadable; see *the service's own memory* in Deployment), `last_kill_at` (the journal timestamp of the newest earlyoom **or kernel OOM** kill the journal followers know, `null` when no follower is running or none saw a kill; the hooks use it to notice a kill without asking the journal), `sampled_at`. Status counts memory, IO pressure, sustained host CPU pressure, disk space and the watched cgroups. *Call first.* |
| `memory` | none | RAM and swap totals, available/free in MiB and % |
| `pressure` | none | PSI for cpu / memory / io (`some`/`full`, avg10/60/300, total) |
| `zram` | none | Per-device size, stored and compressed data, RAM used, compression ratio (`ratio` is `null` below 1 MiB of stored data) |
| `load` | none | 1/5/15 minute load averages, CPU count |
| `top_memory_processes` | `limit` (default 10, clamped to 1..50); `n` is its old name and still works, `limit` wins if both are given | pid, name, rss_mib, cgroup, container_id (the 12-char container id, or `build:<buildid>` for a BuildKit RUN step; both equal the `id` in the `containers` tool; `null` otherwise) |
| `earlyoom` | none | `active` (the unit state from `systemctl is-active earlyoom`; if systemctl gives no state, `active` when an `earlyoom` process is visible in `/proc`, else `unknown`), `kernel_oom_kill_total` (the kernel's lifetime counter), `journal` (where the log fields came from: `following` = the server's long-lived `journalctl -f` child, answered at once; `read` = a one-shot `journalctl` read, used while the follower is down; `unreadable` = neither could read the journal (including journalctl's "not seeing messages from other users and the system" or "insufficient permissions" notices, which it prints instead of failing), so empty `recent_log`/`kills` do not mean there were no kills; `absent` = the machine has no systemd journal at all (none of `/run/log/journal`, `/var/log/journal`, `/run/systemd/journal` exists)), `kernel_journal` (the same four states for the kernel kills, read with `journalctl -k`), `recent_log` (last 10 journal lines, without the `time host unit[pid]:` prefix), `kills_in_log` and `kills` (earlyoom kills parsed from the last 50 journal lines **and kills by the kernel OOM killer** from the kernel journal, merged by time, oldest first, at most 20: `at`, `killer` (`earlyoom` or `kernel`), `signal` (the last one sent; always `SIGKILL` for the kernel), `pid`, `name`, `rss_mib`, and who it was: `uid`, `user`, `ppid`, `parent` (the parent's process name), `cgroup`, `unit` (the systemd unit, e.g. `docker-<id>.scope`, `session-3.scope`, `claude-rc.service`), `container_id` (matches the `containers` tool) and `identified_by`, all `null` when unknown; kernel kills add `constraint` (`memcg`: the victim's cgroup, usually a container, hit its own memory limit; `global`: the machine ran out of memory; `null` for earlyoom kills), `memcg` (the cgroup that hit its limit), `memory_max_mib` (its limit, `null` if unknown) and `oom_score_adj`; see [Identifying killed processes](#identifying-killed-processes); older kills are not covered, use `kernel_oom_kill_total` for the total) |
| `peaks` | `window_s` (default 300, clamped to 1..3600) | Min free RAM / swap, the largest fall of free RAM over `ram_drop_window_s` (`max_ram_drop_pp`, `null` without enough history), the largest RSS of the server itself (`max_server_rss_mib`), max memory PSI, max IO PSI full (`max_psi_io_full_avg10`), max host CPU PSI some (`max_psi_cpu_some_avg10`, `null` without data), the lowest disk `avail_pct` and its mount (`min_disk_avail_pct`, `min_disk_mount`; the minimum over all non-excluded disks, see [Disk exclusion](health.md#disk-exclusion); `null` without data), the lowest `avail_pct` of the disk that holds the Docker data (`min_docker_data_avail_pct`, the mount with `docker_data: true`; `null` without such a mount), kernel OOM kills, `watched` (per cgroup of `SYSMON_WATCH_CGROUPS`: `cgroup`, `name`, `max_working_set_mib`, `max_pct_of_limit`, `max_psi_some_avg10`, `oom_kills` in the window), status transitions and `containers` (the top 10 containers or daemons by `memory_peak_mib`, plus every container with `oom_kills` > 0 in the window even if it is small (at most 10 such extra rows, most kills first), all sorted by `memory_peak_mib`: the container's own `memory.peak` where the kernel has it (cgroup v2, Linux 5.19 or later), so a short allocation that 1 s sampling misses still shows, else the largest sampled `memory.current`; a `memory.peak` counts in the window only when it is new information (the container appeared after the monitor started, or the peak grew since the previous observation), so an old peak is not pulled into a short window; the value is kept after the container is gone, with `oom_kills` (kernel OOM kills of a process of that container seen in the window, from the kernel journal), with `cpu_pct_max`, `io_mib_s_max` (the largest read+write MiB/s the monitor saw for that container in the window; `null` if no rate was ever known), `last_seen`, `id`, `kind`, `runtime`) in the window |
| `disk` | none | `mounts` (sorted by mount point): free space and inodes of the **writable real filesystems** (rw ext2/3/4, xfs, btrfs, f2fs, zfs, vfat, exfat; one row per device: bind mounts of the same device count once, shown at its first visible mount with root `/`, else its shortest visible mount point; read-only and virtual filesystems such as `/`, tmpfs, overlay are skipped). Per mount: `mount`, `fs_type`, `visible`, `size_mib`, `avail_mib` (what an unprivileged user can use), `avail_pct`, `inodes_total`, `inodes_free_pct` (`null` where the filesystem reports 0 inodes, e.g. btrfs), `bind_mounts` (number of other rw mount points of the same device), `docker_data` (`true` if `/var/lib/docker` or a path under it is on this device), `excluded` (`true` if the mount point matches the [disk exclusion](health.md#disk-exclusion) list: it is listed here, but `health` and `peaks` ignore it), `error`. `visible: false` means the service cannot see that filesystem (hidden by an overmount such as `ProtectHome=yes`): the numbers are then `null`. Writability is read from `/proc/1/mountinfo` (the host namespace; `ProtectSystem=strict` makes the service's own view read-only), falling back to `/proc/self/mountinfo`. `health` uses this data (visible, non-excluded disks only) |
| `containers` | `detail` (default false), `limit` (default 10, clamped to 1..50), `sort` (`memory` default, `cpu` or `io`; another value is a tool error) | Per-container resource usage from **cgroup v2 files only** (no Docker socket): `cgroup_version`, `containers_total` (before `limit`), `rate_window_ms` and `rate_source` (see *Containers* below), `containers` (sorted by `sort`, largest first, unknown last, ties by id; the `docker.service` row takes part in the sort and the limit) and `note`. Per row: `id` (the 12-char container id, the unit name for a daemon row, or `build:<buildid>` for a build row), `kind` (`container`, `daemon` or `build`), `runtime` (`docker`, `containerd`, `podman`, `crio`, `kubernetes`), `cgroup`, `memory_current_mib`, `memory_anon_mib` / `memory_file_mib` (`anon` and `file` of the cgroup's `memory.stat`: process memory vs page cache, see *Containers* below; `null` when `memory.stat` is unusable), `memory_peak_mib` (`null` on kernels without `memory.peak`), `memory_max_mib` (`null` = unlimited), `memory_pct_of_host`, `oom_events`, `oom_kills`, `pids`, `cpu_usage_s` (cumulative CPU time in seconds; `cpu_usage_sec` is its old name with the same value), `io_read_mib` / `io_write_mib` (cumulative, summed over all devices), `cpu_max_cores` (the `cpu.max` limit as quota/period in cores, `null` = unlimited or unreadable), `cpu_nr_throttled` / `cpu_throttled_s` (cumulative `nr_throttled` and `throttled_usec` of `cpu.stat`, in seconds; `null` when the key is missing), `cpu_pct` (100 = one full core), `cpu_throttled_pct` (share of the CPU periods of the rate window in which the container was throttled, 0..100; `null` without an earlier observation, when no period elapsed or a counter is missing), `io_read_mib_s` / `io_write_mib_s` (`null` for a container with no earlier observation or a counter that went backwards), `psi` (`cpu`/`memory`/`io`, each `some_avg10` and `full_avg10`, or `null`) and `main_process` (the `comm` of the first process; never the command line). Every value is `null` when its file is missing. See *Containers* below |
| `events` | `window_s` (default 86400, at most the retention of 172800), `kind` (`status`, `kill`, `service` or `all` (default); another value is a tool error), `limit` (default 10, clamped to 1..500), `detail` (default false) | The [event history](#event-history): `persistent` (written to the state directory, so it survives restarts; `false` = memory only), `retention_s`, `events` (newest first: `at`, `kind`, for a status change `from`/`to`/`reasons`, for a kill the `kill` object as in the `earlyoom` tool, for a service start or stop the `service` object (`action`, `version`) with `to` = the effective status then, a `snapshot` of the host and `dropped`) and `dropped_total`; `truncated: true` when older events match too |
| `describe` | `tool` (required) | `tool` and `description`: the full explanation of that tool |

A non-integer argument is a tool error. `peaks` needs the monitor loop (server mode only).

## Identifying killed processes

earlyoom's log line names only the victim's pid, name and uid. Three `bash` processes killed with 1.6 GB each are hard
to tell apart afterwards, so each `kills` item says who the process was:

- **`identified_by: "live"`:** the journal follower sees a new kill line as it is written and reads `/proc/<pid>/status`
  (`PPid`, `Uid`), `/proc/<pid>/cgroup` and the parent's `/proc/<ppid>/comm` at once. At SIGTERM the process usually still
  exists. A pid whose uid differs from the uid in the log line (or, when the line has none, whose name differs) was
  reused by another process and is skipped. The result is kept in a map of the last 100 kills (keyed by pid and the
  journal timestamp), so later `earlyoom` calls can join it. The replayed backlog after a follower restart is not read
  live (only lines younger than 30 s are).
- **`identified_by: "snapshot"`:** at SIGKILL the process is often gone. While the effective health status is not `ok`
  (kills only happen under pressure), the monitor keeps a snapshot of the 20 largest processes by RSS from its last tick
  (pid, name, uid, ppid, parent, cgroup), reusing the `top_memory_processes` reader, so an idle host does no `/proc`
  scan. A gone victim is looked up there by pid and name (and uid when both sides have one); a snapshot older than
  10 minutes is ignored.
- **`identified_by: null`:** neither worked. Only `uid` (from the log line) and `user` are set.
- **`identified_by: "kernel"`:** a kernel OOM kill, identified from the kernel's own lines; see [Kernel OOM kills](#kernel-oom-kills).

**One process, one kill:** earlyoom sends SIGTERM first and SIGKILL when the process does not go away, and logs a line
each time. Lines with the same pid and name (and uid, when both have one), at most 30 s apart, count as one kill in
`kills`, `kills_in_log`, `events` and `last_kill_at`. `at` is the time of the first line, `signal` is the last signal, and
SIGKILL stays once it was sent. `recent_log` still shows every line.

`unit` is the last cgroup path segment ending in `.service` or `.scope`; `container_id` is the same 12-character id as
in `top_memory_processes` and `containers`. `user` comes from `/etc/passwd` (read at most every 5 minutes; `null`
if unreadable or the uid is not listed).

**Privacy:** the command line that earlyoom writes into its log since version 1.8 is cut from `recent_log`, together with short entries in the second after it that may be part of it. The server never reads `/proc/<pid>/cmdline` or `/proc/<pid>/environ`, for kills or anywhere else, because
command lines and environments often hold tokens and passwords. For processes it reads only `comm`, `status` (`Name`,
`PPid`, `Uid`, `VmRSS`) and `cgroup`.

## Kernel OOM kills

earlyoom is not the only killer. When a container hits its own limit (`docker run --memory 200m`), or when the machine
runs out of memory before earlyoom acts (or without earlyoom), the **kernel** OOM killer kills a process. Before this was
reported, only `kernel_oom_kill_total` and `peaks.kernel_oom_kills` moved: the `kills` list, `last_kill_at` and the
events stayed empty, so the hook never explained it. A second follower reads the kernel journal (`journalctl -k -n 200 -f
--no-pager -o short-iso`, one child, the same 2 s to 60 s backoff, no-access detection, explicit kill on shutdown, one
`warn` line and not one per retry when `journalctl` or the journal is missing; the lines are filtered in the server, `journalctl --grep` is not used because
it may not be compiled in). Its state is `kernel_journal` in the `earlyoom` tool (`following`, `read` for the single-flight
cached one-shot `journalctl -k -n 200` fallback, `unreadable`, `absent`). The unit needs no new privilege: kernel messages
are in the system journal that `systemd-journal` already grants.

The kernel prints two lines per kill, in either order within a moment, and the server joins them by pid (an older kernel
that prints only one of them still gives a kill, after 2 s):

```
kernel: oom-kill:constraint=CONSTRAINT_MEMCG,...,oom_memcg=/system.slice/docker-6782...scope,task_memcg=/system.slice/docker-6782...scope,task=python,pid=23508,uid=0
kernel: Memory cgroup out of memory: Killed process 23508 (python) total-vm:420980kB, anon-rss:203776kB, file-rss:4216kB, shmem-rss:0kB, UID:0 pgtables:456kB oom_score_adj:0
```

The kill joins the `kills` list of the `earlyoom` tool (merged with earlyoom's by time, same cap of 20) as

```json
{"at":"2026-12-13T06:59:11+00:00","killer":"kernel","signal":"SIGKILL","pid":23508,"name":"python","rss_mib":203,
 "uid":0,"user":"root","ppid":null,"parent":null,"cgroup":"/system.slice/docker-6782...scope",
 "unit":"docker-6782...scope","container_id":"6782d927aa7e","identified_by":"kernel",
 "constraint":"memcg","memcg":"/system.slice/docker-6782...scope","memory_max_mib":200,"oom_score_adj":0}
```

- `constraint` is `memcg` (the victim's cgroup hit its own limit; `memcg` is that cgroup, usually a container) or `global`
  (the machine ran out of memory; the cgroup of a user-slice kill such as `/user.slice/user-1002.slice/...` shows in
  `cgroup`/`unit`); `null` when unknown or for another constraint (cpuset, mempolicy).
- **`identified_by: "kernel"`:** the victim is already dead, so nothing is read from `/proc`. `uid` and `rss_mib`
  (anon + file + shmem RSS) come from the line, `user` from `/etc/passwd`, `cgroup` is `task_memcg`, `unit` and
  `container_id` are derived from it like for other kills, `ppid` and `parent` are `null`. Command lines and environments
  are still never read.
- **`memory_max_mib`** is the `memory.max` of `oom_memcg`, read live while that cgroup exists. A `--rm` container is gone
  when the line is read, so the container ticks keep the last `memory.max` and `memory.peak` of up to 256 cgroups and the
  value is looked up there; `null` if neither knows it.
- `health.last_kill_at` is the newer of the earlyoom and kernel kills, so the post hook explains a kernel kill like an
  earlyoom kill (see [Client hooks](hooks.md#client-hooks---hook)). A new kernel kill (younger than 30 s, not the replayed backlog of
  a restarted follower) is also stored as a [`kill` event](#event-history) and counted in `oom_kills` of the container's row
  in `peaks`. A restart does not store the same kill again.
- Measured on the VM: a container with `--memory 200m` allocating 200 MiB was killed by the kernel; before this change
  only `kernel_oom_kill_total` increased, and its `peaks` row showed `memory_peak_mib` 5.6 (1 s sampling missed the
  allocation) instead of about 200.

## Event history

The `events` tool answers "what happened while I was not looking?" without a full time series. The server records one
event on

- **every effective health status change** (the same moments as the push notifications: `from`, `to` and the `reasons`
  of the `health` tool), and
- **every new OOM kill**, by earlyoom or by the kernel OOM killer, that a journal follower sees as it happens (not the replayed backlog; a kill that is already
  stored is not stored again after a restart, and a SIGKILL after a stored SIGTERM only changes the event's `signal`). The `kill` object is the one the `earlyoom` tool renders (`killer`, `signal`, `pid`,
  `name`, `rss_mib`, `uid`, `user`, `ppid`, `parent`, `cgroup`, `unit`, `container_id`, `identified_by`, for kernel kills also `constraint`, `memcg`,
  `memory_max_mib`, `oom_score_adj`, plus the journal `at`), and
- **every service start and stop** (`kind: "service"`). The `service` object is `{"action":"start"|"stop","version":"..."}`
  and `to` is the effective health status at that moment. A **start** is recorded when the monitor has its first sample
  (not at process start), so it carries a real status: the first assessed one. A process that never gets a sample records
  no start. A **stop** is recorded on a graceful shutdown (SIGTERM/SIGINT, stdin EOF) with the last effective status; a
  crash, a failed start or SIGKILL records nothing. Why: without them the history could end in `ok -> critical` while a restarted service
  runs fine; now a restart reads `... critical, stop (critical), start (ok)`. Service events use the same rate limit and
  storage as the others, and `kind=service` selects them. Files written by older versions (without the kind) load unchanged.

Each event carries a `snapshot`: `ram_available_pct`, `swap_free_pct`, memory PSI `some`/`full` avg10, IO PSI `full`
avg10, CPU PSI `some` avg10, the **top 5 processes by RSS** (`pid`, `name`, `uid`, `rss_mib`, `container_id`, `unit`) and
the **top 5 containers by memory** (`id`, `kind`, `memory_current_mib`, `memory_anon_mib`, `memory_file_mib`, `cpu_pct`, `cpu_throttled_pct`, `io_read_mib_s`, `io_write_mib_s`,
from the monitor's last two container observations; empty without cgroup v2 data). The scalar values are those of the
monitor's last sample, the top-process scan runs only when an event is recorded.

```json
{"at":"2026-12-12T20:26:11.637Z","kind":"status","from":"ok","to":"critical",
 "reasons":["RAM available 4.1% (< 5%)","reduce parallel containers/jobs; ..."],"kill":null,
 "snapshot":{"ram_available_pct":4.1,"swap_free_pct":39.1,"psi_memory_some_avg10":31.2,"psi_memory_full_avg10":12.5,
  "psi_io_full_avg10":0.4,"psi_cpu_some_avg10":2.1,
  "top_processes":[{"pid":4978,"name":"java","uid":1000,"rss_mib":1661,"container_id":"eff86e7b774b","unit":"docker-eff86e7b774b0123....scope"}],
  "top_containers":[{"id":"eff86e7b774b","kind":"container","memory_current_mib":1700.3,"memory_anon_mib":420.1,"memory_file_mib":1250.4,"cpu_pct":180.2,"cpu_throttled_pct":0,"io_read_mib_s":0,"io_write_mib_s":12.5}]},
 "dropped":0}
```

**Storage.** One JSON object per line (JSON Lines) in `events.jsonl` in the state directory: `$STATE_DIRECTORY` (set by
systemd's `StateDirectory=`) if present, else `SYSMON_STATE_DIR`, else nothing: the events are then kept in memory only
(`persistent: false`) and lost on restart. A directory that does not exist or is not writable gives one `warn` log line
and the same memory-only fallback until the next start. A write that fails **later** (a full disk) also gives one `warn` line and
`persistent: false`, but the first event at least a minute later rewrites the file from memory, so the history survives once
there is space again. The unit ships `StateDirectory=sysmon-mcp` (`/var/lib/private/sysmon-mcp` with
`DynamicUser=yes`, mode 0700). Lines are appended and flushed to the OS; there is no fsync per line (a power loss can
lose the last seconds, never earlier events; a torn last line is skipped on load). When the signal of a stored kill changes, the file is rewritten. The file and its compaction temp file are created
with mode **0600 whatever the umask**, and an existing file that is wider is tightened to 0600 when the service opens it (best effort: one `warn` log line if that fails). On start the file is read back
(malformed and expired lines are skipped), so the history survives service restarts and reboots.

On an immutable OS where `/var/lib` is not persistent (Kairos), the state directory must be the persistent bind mount at the
moment the process starts: a process that starts first would load an empty history and later write over the persistent file.
The Kairos bundle therefore ships a mount unit and a drop-in that make the service wait for the mount; see
[Kairos](deployment.md#kairos-immutable-os).

**Bounds.** Events older than **48 h** are dropped (so at least 24 h is always available; `window_s` is at most the
retention), and the kept lines never exceed **1 MiB** (several hundred events): when the file passes the cap the oldest events
are dropped down to 75 % of it and the file is rewritten to a temporary file and renamed over the old one (atomic);
expired events are removed the same way at most once per hour. At most **60 events per minute** are recorded: the excess
is counted and the next event reports it as `dropped` (and `dropped_total` sums them), so a flapping status cannot fill
the disk. The retention, cap and rate are constants, not variables: they are sized so that the state stays tiny, and a
setting that could shrink the history below 24 h would defeat the purpose.

**Privacy.** Snapshots hold names, ids and numbers only: never a command line or an environment (see Security).

## Containers

The `containers` tool reads cgroup v2 files under `/sys/fs/cgroup` and nothing else: no Docker socket, no API. The
consequence is that **container names are not available**, only ids. Match a row with
`docker ps --no-trunc | grep <id>` (the 12-char `id` is a prefix of the full container id). On cgroup v1 (no
`cgroup.controllers`) the list is empty and `note` says so.

- Discovery walks at most 6 directory levels and at most 2000 directories per read, breadth-first (shallow
  `system.slice` and `user@<uid>.service` levels come before a wide subtree), children in ordinal order, so a cut-off
  is deterministic. It skips symlinks and does not descend into a container's or build's cgroup. When the cap is hit
  the walk stops and `note` says it was truncated (otherwise `note` is `null`). Depth 6 reaches rootless Docker and
  Podman scopes such as `/user.slice/user-1000.slice/user@1000.service/user.slice/libpod-<id>.scope` (level 5). It
  recognises `docker-<id>.scope` and `docker/<id>` (`docker`), `*containerd-<id>.scope` (`containerd`),
  `libpod-<id>.scope` (`podman`), `crio-<id>.scope` (`crio`) and an unprefixed id under `kubepods` (`kubernetes`).
- `memory_current_mib` includes the page cache, which the kernel reclaims under pressure: on a host that pulled images,
  containerd showed 2.1 GB (26.7 % of the host), almost all of it reclaimable cache. `memory_anon_mib` (`anon` of the
  cgroup's `memory.stat`, the processes' own memory) and `memory_file_mib` (`file`, the page cache) split it; read
  `memory_anon_mib` to judge real pressure. They do not add up to `memory_current_mib` exactly (kernel memory, shmem
  and so on are counted in the total). `null` when `memory.stat` is missing or has no such key.
- **CPU limit and throttling.** `cpu_max_cores` is `cpu.max` quota divided by period (`2.0` for `200000 100000`; `null`
  for `max`, i.e. no limit, or an unreadable file). `cpu_nr_throttled` and `cpu_throttled_s` are the cumulative
  `nr_throttled` and `throttled_usec` of `cpu.stat`. `cpu_throttled_pct` is the rate over the same window as `cpu_pct`:
  the growth of `nr_throttled` divided by the growth of `nr_periods`, in percent (`null` when no period elapsed, a
  counter is missing or went backwards). It is per-container information only: it never raises a warning, never changes
  the `health` status and adds no note. Event snapshots carry `cpu_throttled_pct` for their top containers.
- A row with `kind: "daemon"` and `id: "docker.service"` (and `containerd.service`, if present) is the daemon's own
  cgroup under `system.slice`: the daemon processes themselves, **not** the work of builds. A rootless daemon in
  `/user.slice/user-<uid>.slice/user@<uid>.service/app.slice/` gets the id `docker.service@uid<uid>` (or
  `containerd.service@uid<uid>`), e.g. `docker.service@uid1000`.
- A BuildKit `RUN` step (Docker with the systemd cgroup driver) runs in its own transient cgroup named
  `<slice>:docker:<buildid>`, e.g. `system.slice/system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m` (the id is 20 to 32
  lowercase letters or digits; only the prefix `docker` is accepted). It is a row with `kind: "build"`,
  `runtime: "docker"` and `id: "build:<buildid>"`, with the same metrics, rates, sorting, limit and peaks as a container.
  It exists only while the step runs, so a build is easy to miss between calls: the `peaks` tool keeps its maxima
  (`kind: "build"`) for its window. A build row seen for the first time has no monitor rate yet, so that call samples
  (about 500 ms) instead.
- An `io.stat` that is readable but empty (nothing has done IO in the cgroup yet) gives `io_read_mib` and
  `io_write_mib` of 0 and rates of 0, not `null`; `null` stays for a missing or unreadable file.
- `cpu_usage_s`, `io_read_mib`, `io_write_mib` and the OOM counters are cumulative since the cgroup was created.
- **Rates.** `cpu_pct`, `io_read_mib_s` and `io_write_mib_s` come from two observations. In server mode the monitor reads
  the cgroup tree on its ticks (at most once per second, at most 64 containers tracked, the ones with most memory). If
  its newest observation is at most three intervals old (`rate_source: "monitor"`), the call does not wait. Without a
  monitor (stdio, `--check`), with stale data, or when a listed container is not tracked yet, the tool reads twice,
  500 ms apart (`rate_source: "sampled"`, so the call takes about half a second). `rate_window_ms` is the real time
  between the two observations. A counter that went backwards (a recreated cgroup) gives `null`, never a negative rate.
- **`sort`:** `memory` (current memory, default), `cpu` (`cpu_pct`) or `io` (read plus write MiB/s). Rows with an unknown
  value come last.
- **Peaks.** The `peaks` tool lists per-container maxima over its window. They are kept in 10 s buckets (so the window
  edge is up to 10 s fuzzy), at most 32 containers per bucket: a new id displaces the one with the smallest memory peak
  only if it has more memory. The result is the top 10 by memory peak plus the OOM-killed containers outside it (at most 10, most kills first), so a small container killed at its own limit is not pushed out by large ones. Memory stays bounded (about 360 buckets of at most 32 small records).
- `main_process` is `/proc/<pid>/comm` of the first pid in `cgroup.procs` (or, if the container's own list is empty,
  of the first pid found breadth-first in child cgroups, up to 3 levels and 16 directories deep: rootless Podman puts
  its processes in `container/init`). Command lines and environments are never read.
