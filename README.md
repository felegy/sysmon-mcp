# sysmon-mcp

[![CI](https://github.com/felegy/sysmon-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/felegy/sysmon-mcp/actions/workflows/ci.yml)

A small, read-only **MCP server** that reports Linux system health (memory, swap, PSI, zram, load,
earlyoom) to AI coding agents such as **Claude Code** and **GitHub Copilot CLI**. It also pushes a notification
when the health status changes. Agents can then reduce parallel work (Docker containers, builds, test suites)
**before** earlyoom kills it.

It is a single **.NET 10 Native AOT** binary with no runtime dependencies (version 0.8.0, see
[`src/SysMon/SysMon.csproj`](src/SysMon/SysMon.csproj)). It runs as a hardened **systemd system service**, so the
unprivileged agent user cannot stop it or tamper with it.

The original proof of concept (a single file, legacy MCP only, no tests) is kept in
[`docs/poc/`](docs/poc/Program.cs) for reference. The design brief is in
[`sysmon-mcp-agent-prompt.md`](sysmon-mcp-agent-prompt.md).

## Background

The target is an agent VM (Ubuntu, 8 GB RAM) with **zram** swap (~3.9 GiB) and **earlyoom**. earlyoom kills
the largest process when available RAM is below 5% **and** free swap is below 10% (`-m 5 -s 10`). Agents often
start many containers in parallel and cannot see the machine's memory state, so earlyoom kills their work
without warning (exit 137, `OOMKilled=false`). sysmon-mcp gives agents that view and warns them before the kill.

## Features

- **Dual-era MCP.** The era is chosen per request by `EraSelector`:
  - **Modern**, protocol revision `2026-07-28`: stateless, no `initialize`, per-request `_meta`,
    `server/discover`, `subscriptions/listen`.
  - **Legacy**, `2025-03-26`, `2025-06-18`, `2025-11-25`: `initialize` handshake, standalone `GET` SSE stream,
    `notifications/message`.
  - Selection rules, in order:
    1. A request whose `params._meta` has `io.modelcontextprotocol/protocolVersion` is modern. Over HTTP the
       `MCP-Protocol-Version` header must equal it, `Mcp-Method` must equal the method, and for `tools/call`
       (`name`) and `resources/read` (`uri`) `Mcp-Name` must equal the body value (plain or `=?base64?...?=`).
       A missing or different header gives HTTP 400 / `-32020`. A version other than `2026-07-28` gives
       400 / `-32022`.
    2. `MCP-Protocol-Version: 2026-07-28` without that `_meta` key gives 400 / `-32020`.
    3. Anything else is legacy. If the header is present it must be a legacy version (else 400 / `-32022`).
       **A request with neither marker is treated as legacy `2025-03-26`** (no `outputSchema`, no
       `structuredContent`). Over stdio, the version negotiated by `initialize` is used instead.
  - Notifications and JSON-RPC responses are never era-validated: they get `202 Accepted` with an empty body.
  - An unknown method is HTTP 404 / `-32601` in the modern era and HTTP 200 with the error in the legacy era.
- **Transports:** stdio (newline-delimited JSON), HTTP over TCP, HTTP over a Unix domain socket. The HTTP
  endpoint is `/mcp`. The HTTP layer is hand-written (one request per connection, `Connection: close`).
- **Tools** (all read-only: `readOnlyHint`). Results are JSON in `text` content, plus `structuredContent` for the
  modern era and legacy `2025-06-18`/`2025-11-25`. A failing tool returns `isError: true`, never a crash.

  | Tool | Args | Returns |
  |---|---|---|
  | `health` | none | `status` (`ok`/`warn`/`critical`), `fresh_status`, `monitor_status`, `reasons`, `memory`, `psi_memory`, `psi_memory_some_rate_pct` / `psi_memory_full_rate_pct` (stall rate of the memory PSI lines over the last `psi_fast_window_s`, in percent of wall time; `null` without enough history, without totals, in `--check`, or with the window off), `psi_io`, `psi_cpu` (host `/proc/pressure/cpu`, `null` if unreadable), `notes` (informational lines that never change the status), `disk_busy_pct` (utilisation 0..100 of the busiest bottom-layer block device, average over the last 10 s or the standalone sample window, `null` without data), `disk_queue_depth` (average queue depth of the deepest block device, 2 decimals, `null` without data), `disk_window_s` (length in seconds of the window behind both), `io_psi_without_disk_activity` (`true` when IO PSI is over the threshold but no disk is congested, see below; the name is kept for compatibility), `watched` (one object per cgroup in `SYSMON_WATCH_CGROUPS`, `[]` by default, see [Watching the agent slice](#watching-the-agent-slice): `cgroup`, `name`, `present`, `memory_current_mib`, `working_set_mib`, `memory_anon_mib`, `memory_file_mib`, `memory_high_mib` and `memory_max_mib` (`null` = max), `swap_current_mib`, `swap_max_mib`, `limit` (`high`, `max` or `null`), `pct_of_limit`, `events` (`high`, `max`, `oom`, `oom_kill`), `psi_memory` (`some_avg10`, `full_avg10`), `stall_rate_pct` (stall rate of its memory PSI full line since the previous monitor sample, 0..100, `null` when unknown; a tool call reports the monitor's last rate if it is at most 5 s old, it never measures one itself); a cgroup that does not exist yet has `present: false` and nulls), `disks` (visible, non-excluded disks only, see [Disk exclusion](#disk-exclusion): `mount`, `avail_pct`, `avail_mib`, `inodes_free_pct`, `docker_data`), `server_rss_mib` / `server_rss_peak_mib` (VmRSS and VmHWM of the server process itself, in MiB, `null` if `/proc/self/status` is unreadable; see *the service's own memory* in Deployment), `last_kill_at` (the journal timestamp of the newest earlyoom **or kernel OOM** kill the journal followers know, `null` when no follower is running or none saw a kill; the hooks use it to notice a kill without asking the journal), `sampled_at`. Status counts memory, IO pressure, sustained host CPU pressure, disk space and the watched cgroups. *Call first.* |
  | `memory` | none | RAM and swap totals, available/free in MiB and % |
  | `pressure` | none | PSI for cpu / memory / io (`some`/`full`, avg10/60/300, total) |
  | `zram` | none | Per-device size, stored and compressed data, RAM used, compression ratio (`ratio` is `null` below 1 MiB of stored data) |
  | `load` | none | 1/5/15 minute load averages, CPU count |
  | `top_memory_processes` | `n` (default 10, clamped to 1..50) | pid, name, rss_mib, cgroup, container_id (the 12-char container id, or `build:<buildid>` for a BuildKit RUN step; both equal the `id` in the `containers` tool; `null` otherwise) |
  | `earlyoom` | none | `active` (the unit state from `systemctl is-active earlyoom`; if systemctl gives no state, `active` when an `earlyoom` process is visible in `/proc`, else `unknown`), `kernel_oom_kill_total` (the kernel's lifetime counter), `journal` (where the log fields came from: `following` = the server's long-lived `journalctl -f` child, answered at once; `read` = a one-shot `journalctl` read, used while the follower is down; `unreadable` = neither could read the journal (including journalctl's "not seeing messages from other users and the system" or "insufficient permissions" notices, which it prints instead of failing), so empty `recent_log`/`kills` do not mean there were no kills; `absent` = the machine has no systemd journal at all (none of `/run/log/journal`, `/var/log/journal`, `/run/systemd/journal` exists)), `kernel_journal` (the same four states for the kernel kills, read with `journalctl -k`), `recent_log` (last 10 journal lines, without the `time host unit[pid]:` prefix), `kills_in_log` and `kills` (earlyoom kills parsed from the last 50 journal lines **and kills by the kernel OOM killer** from the kernel journal, merged by time, oldest first, at most 20: `at`, `killer` (`earlyoom` or `kernel`), `signal` (always `SIGKILL` for the kernel), `pid`, `name`, `rss_mib`, and who it was: `uid`, `user`, `ppid`, `parent` (the parent's process name), `cgroup`, `unit` (the systemd unit, e.g. `docker-<id>.scope`, `session-3.scope`, `claude-rc.service`), `container_id` (matches the `containers` tool) and `identified_by`, all `null` when unknown; kernel kills add `constraint` (`memcg`: the victim's cgroup, usually a container, hit its own memory limit; `global`: the machine ran out of memory; `null` for earlyoom kills), `memcg` (the cgroup that hit its limit), `memory_max_mib` (its limit, `null` if unknown) and `oom_score_adj`; see [Identifying killed processes](#identifying-killed-processes); older kills are not covered, use `kernel_oom_kill_total` for the total) |
  | `peaks` | `window_s` (default 300, clamped to 1..3600) | Min free RAM / swap, the largest fall of free RAM over `ram_drop_window_s` (`max_ram_drop_pp`, `null` without enough history), the largest RSS of the server itself (`max_server_rss_mib`), max memory PSI, max IO PSI full (`max_psi_io_full_avg10`), max host CPU PSI some (`max_psi_cpu_some_avg10`, `null` without data), the lowest disk `avail_pct` and its mount (`min_disk_avail_pct`, `min_disk_mount`; the minimum over all non-excluded disks, see [Disk exclusion](#disk-exclusion); `null` without data), the lowest `avail_pct` of the disk that holds the Docker data (`min_docker_data_avail_pct`, the mount with `docker_data: true`; `null` without such a mount), kernel OOM kills, `watched` (per cgroup of `SYSMON_WATCH_CGROUPS`: `cgroup`, `name`, `max_working_set_mib`, `max_pct_of_limit`, `max_psi_some_avg10`, `oom_kills` in the window), status transitions and `containers` (the top 10 containers or daemons by `memory_peak_mib`, plus every container with `oom_kills` > 0 in the window even if it is small (at most 10 such extra rows, most kills first), all sorted by `memory_peak_mib`: the container's own `memory.peak` where the kernel has it (cgroup v2, Linux 5.19 or later), so a short allocation that 1 s sampling misses still shows, else the largest sampled `memory.current`; a `memory.peak` counts in the window only when it is new information (the container appeared after the monitor started, or the peak grew since the previous observation), so an old peak is not pulled into a short window; the value is kept after the container is gone, with `oom_kills` (kernel OOM kills of a process of that container seen in the window, from the kernel journal), with `cpu_pct_max`, `io_mib_s_max` (the largest read+write MiB/s the monitor saw for that container in the window; `null` if no rate was ever known), `last_seen`, `id`, `kind`, `runtime`) in the window |
  | `disk` | none | `mounts` (sorted by mount point): free space and inodes of the **writable real filesystems** (rw ext2/3/4, xfs, btrfs, f2fs, zfs, vfat, exfat; one row per device: bind mounts of the same device count once, shown at its first visible mount with root `/`, else its shortest visible mount point; read-only and virtual filesystems such as `/`, tmpfs, overlay are skipped). Per mount: `mount`, `fs_type`, `visible`, `size_mib`, `avail_mib` (what an unprivileged user can use), `avail_pct`, `inodes_total`, `inodes_free_pct` (`null` where the filesystem reports 0 inodes, e.g. btrfs), `bind_mounts` (number of other rw mount points of the same device), `docker_data` (`true` if `/var/lib/docker` or a path under it is on this device), `excluded` (`true` if the mount point matches the [disk exclusion](#disk-exclusion) list: it is listed here, but `health` and `peaks` ignore it), `error`. `visible: false` means the service cannot see that filesystem (hidden by an overmount such as `ProtectHome=yes`): the numbers are then `null`. Writability is read from `/proc/1/mountinfo` (the host namespace; `ProtectSystem=strict` makes the service's own view read-only), falling back to `/proc/self/mountinfo`. `health` uses this data (visible, non-excluded disks only) |
  | `containers` | `limit` (default 20, clamped to 1..50), `sort` (`memory` default, `cpu` or `io`; another value is a tool error) | Per-container resource usage from **cgroup v2 files only** (no Docker socket): `cgroup_version`, `containers_total` (before `limit`), `rate_window_ms` and `rate_source` (see *Containers* below), `containers` (sorted by `sort`, largest first, unknown last, ties by id; the `docker.service` row takes part in the sort and the limit) and `note`. Per row: `id` (the 12-char container id, the unit name for a daemon row, or `build:<buildid>` for a build row), `kind` (`container`, `daemon` or `build`), `runtime` (`docker`, `containerd`, `podman`, `crio`, `kubernetes`), `cgroup`, `memory_current_mib`, `memory_anon_mib` / `memory_file_mib` (`anon` and `file` of the cgroup's `memory.stat`: process memory vs page cache, see *Containers* below; `null` when `memory.stat` is unusable), `memory_peak_mib` (`null` on kernels without `memory.peak`), `memory_max_mib` (`null` = unlimited), `memory_pct_of_host`, `oom_events`, `oom_kills`, `pids`, `cpu_usage_sec` (cumulative CPU time), `io_read_mib` / `io_write_mib` (cumulative, summed over all devices), `cpu_max_cores` (the `cpu.max` limit as quota/period in cores, `null` = unlimited or unreadable), `cpu_nr_throttled` / `cpu_throttled_s` (cumulative `nr_throttled` and `throttled_usec` of `cpu.stat`, in seconds; `null` when the key is missing), `cpu_pct` (100 = one full core), `cpu_throttled_pct` (share of the CPU periods of the rate window in which the container was throttled, 0..100; `null` without an earlier observation, when no period elapsed or a counter is missing), `io_read_mib_s` / `io_write_mib_s` (`null` for a container with no earlier observation or a counter that went backwards), `psi` (`cpu`/`memory`/`io`, each `some_avg10` and `full_avg10`, or `null`) and `main_process` (the `comm` of the first process; never the command line). Every value is `null` when its file is missing. See *Containers* below |
  | `events` | `window_s` (default 86400, at most the retention of 172800), `kind` (`status`, `kill`, `service` or `all` (default); another value is a tool error), `limit` (default 50, clamped to 1..500) | The [event history](#event-history): `persistent` (written to the state directory, so it survives restarts; `false` = memory only), `retention_s`, `events` (newest first: `at`, `kind`, for a status change `from`/`to`/`reasons`, for a kill the `kill` object as in the `earlyoom` tool, for a service start or stop the `service` object (`action`, `version`) with `to` = the effective status then, a `snapshot` of the host and `dropped`) and `dropped_total` |

  A non-integer argument is a tool error. `peaks` needs the monitor loop (server mode only).
- **Resource:** `sysmon://health` (`application/json`): the same payload as the `health` tool.
- **Capabilities:** modern `server/discover` advertises `tools` and `resources.subscribe: true` (the closest match
  for `subscriptions/listen`). Legacy `initialize` advertises `tools`, `resources` (empty) and `logging`.
  Both carry `instructions` text that tells the agent to call `health` first.
- **Push** (on every change of the effective status):
  - Modern: `subscriptions/listen` with `resourceSubscriptions: ["sysmon://health"]` returns an acknowledgement and
    then `notifications/resources/updated`. Over HTTP it is an SSE stream with a keepalive comment every 15 s;
    over stdio the messages are lines. On SIGTERM the listen request completes gracefully. Other filter entries
    are not honored, and `notifications/cancelled` ends a listen over stdio.
  - Legacy over HTTP: `GET /mcp` with `Accept: text/event-stream` sends the current status first, then
    `notifications/message` (`logger: "sysmon"`, `data: {status, reasons}`).
  - Legacy over stdio: after a successful `initialize`, the same `notifications/message` lines are written to stdout.
- **Monitor loop:** one dedicated thread samples every `SYSMON_INTERVAL_MS`. It escalates at once and
  de-escalates only after **5 consecutive calmer samples** (hysteresis), and then only down to the worst level seen
  in that calm run. It feeds the `peaks` ring buffer (one hour of samples, at most 20000 samples, at most 256
  transitions).
- **Limits on push:** at most 32 subscribers, each with a queue of 16 messages. A subscriber whose queue is full is
  dropped, so a slow client never blocks the loop. A new subscriber over the cap gets HTTP 503
  (`Retry-After: 1`) or, over stdio, a JSON-RPC error.
- **Not implemented:** pushing at once on a real earlyoom kill and recording the victim in `peaks`. The server does
  follow the earlyoom journal (one long-lived `journalctl -f` child, restarted with a 2 s to 60 s backoff, killed on
  shutdown) to keep the last 50 lines for the `earlyoom` tool; if the follower is down, the tool falls back to a
  cached one-shot read. A second follower with the same process handling (`journalctl -k -n 200 -f`, kernel messages of
  this boot) keeps the kernel OOM kills; see [Kernel OOM kills](#kernel-oom-kills).

### Identifying killed processes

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

`unit` is the last cgroup path segment ending in `.service` or `.scope`; `container_id` is the same 12-character id as
in `top_memory_processes` and `containers`. `user` comes from `/etc/passwd` (read at most every 5 minutes; `null`
if unreadable or the uid is not listed).

**Privacy:** the server never reads `/proc/<pid>/cmdline` or `/proc/<pid>/environ`, for kills or anywhere else, because
command lines and environments often hold tokens and passwords. For processes it reads only `comm`, `status` (`Name`,
`PPid`, `Uid`, `VmRSS`) and `cgroup`.

### Kernel OOM kills

earlyoom is not the only killer. When a container hits its own limit (`docker run --memory 200m`), or when the machine
runs out of memory before earlyoom acts (or without earlyoom), the **kernel** OOM killer kills a process. Before this was
reported, only `kernel_oom_kill_total` and `peaks.kernel_oom_kills` moved: the `kills` list, `last_kill_at` and the
events stayed empty, so the hook never explained it. A second follower reads the kernel journal (`journalctl -k -n 200 -f
--no-pager -o short-iso`, one child, the same 2 s to 60 s backoff, no-access detection, explicit kill on shutdown, quiet
when `journalctl` or the journal is missing; the lines are filtered in the server, `journalctl --grep` is not used because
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
  earlyoom kill (see [Client hooks](#client-hooks---hook)). A new kernel kill (younger than 30 s, not the replayed backlog of
  a restarted follower) is also stored as a [`kill` event](#event-history) and counted in `oom_kills` of the container's row
  in `peaks`. A restart does not store the same kill again.
- Measured on the VM: a container with `--memory 200m` allocating 200 MiB was killed by the kernel; before this change
  only `kernel_oom_kill_total` increased, and its `peaks` row showed `memory_peak_mib` 5.6 (1 s sampling missed the
  allocation) instead of about 200.

### Event history

The `events` tool answers "what happened while I was not looking?" without a full time series. The server records one
event on

- **every effective health status change** (the same moments as the push notifications: `from`, `to` and the `reasons`
  of the `health` tool), and
- **every new OOM kill**, by earlyoom or by the kernel OOM killer, that a journal follower sees as it happens (not the replayed backlog; a kill that is already
  stored is not stored again after a restart). The `kill` object is the one the `earlyoom` tool renders (`killer`, `signal`, `pid`,
  `name`, `rss_mib`, `uid`, `user`, `ppid`, `parent`, `cgroup`, `unit`, `container_id`, `identified_by`, for kernel kills also `constraint`, `memcg`,
  `memory_max_mib`, `oom_score_adj`, plus the journal `at`), and
- **every service start and stop** (`kind: "service"`). The `service` object is `{"action":"start"|"stop","version":"..."}`
  and `to` is the effective health status at that moment. A **start** is recorded when the monitor has its first sample
  (not at process start), so it carries a real status: the first assessed one. A process that never gets a sample records
  no start. A **stop** is recorded on a graceful shutdown (SIGTERM/SIGINT, stdin EOF) with the last effective status; a
  crash or SIGKILL records nothing. Why: without them the history could end in `ok -> critical` while a restarted service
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
and the same memory-only fallback. The unit ships `StateDirectory=sysmon-mcp` (`/var/lib/private/sysmon-mcp` with
`DynamicUser=yes`, mode 0700). Lines are appended and flushed to the OS; there is no fsync per line (a power loss can
lose the last seconds, never earlier events; a torn last line is skipped on load). The file and its compaction temp file are created
with mode **0600 whatever the umask**, and an existing file that is wider is tightened to 0600 when the service opens it (best effort: one `warn` log line if that fails). On start the file is read back
(malformed and expired lines are skipped), so the history survives service restarts and reboots.

On an immutable OS where `/var/lib` is not persistent (Kairos), the state directory must be the persistent bind mount at the
moment the process starts: a process that starts first would load an empty history and later write over the persistent file.
The Kairos bundle therefore ships a mount unit and a drop-in that make the service wait for the mount; see
[Kairos](#kairos-immutable-os).

**Bounds.** Events older than **48 h** are dropped (so at least 24 h is always available; `window_s` is at most the
retention), and the kept lines never exceed **1 MiB** (several hundred events): when the file passes the cap the oldest events
are dropped down to 75 % of it and the file is rewritten to a temporary file and renamed over the old one (atomic);
expired events are removed the same way at most once per hour. At most **60 events per minute** are recorded: the excess
is counted and the next event reports it as `dropped` (and `dropped_total` sums them), so a flapping status cannot fill
the disk. The retention, cap and rate are constants, not variables: they are sized so that the state stays tiny, and a
setting that could shrink the history below 24 h would defeat the purpose.

**Privacy.** Snapshots hold names, ids and numbers only: never a command line or an environment (see Security).

### Containers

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
- `cpu_usage_sec`, `io_read_mib`, `io_write_mib` and the OOM counters are cumulative since the cgroup was created.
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

## Health assessment

| Condition | Status |
|---|---|
| RAM available < 10% (`ram_crit`) | `critical` |
| RAM available < 20% (`ram_warn`) | `warn` |
| Swap free < 15% (`swap_warn`), only if swap exists | `warn` |
| RAM available is still above `ram_warn` but has fallen at least `ram_drop_pp` (15) percentage points over the last `ram_drop_window_s` (10) seconds, and at that rate would reach `ram_warn` within `ram_drop_horizon_s` (30) seconds | `warn`, **never `critical`**. Early warning for a fast fall; below `ram_warn` the normal rule applies. `ram_drop_pp=0` disables it. See below |
| Memory PSI `full avg10` > 10 (`psi_full_crit`), unless the stall rate has already fallen below it (see *Fast PSI recovery*) | `critical` |
| Memory PSI `some avg10` > 20 (`psi_some_warn`), same exception | `warn` |
| IO PSI `full avg10` > 20 (`io_full_warn`), **and** a disk is congested (`io_queue_min` or `io_busy_min`, see below) | `warn` (never `critical`: IO stalls do not cause OOM kills). `full avg60` > 20 only **holds** a warning that `avg10` already started (and the monitor still has in effect), through short dips of `avg10` under sustained load, and only **while a disk is still congested** (the newest 10 s average); it never starts or re-arms one, so a decaying `avg60` cannot bring a cleared warning back. Once the disk is calm the warning is no longer held and the usual calm samples clear it, so a long `avg60` tail does not bridge an idle disk. A standalone `--check` has no monitor and sees only the `avg10` rule. `io_full_warn` was 10 before this version (set `io_full_warn=10` to get that threshold back, with the new gated hold) |
| IO PSI `full avg10` > 10 (`io_note`) and below the warning, **and** a disk is congested | no change of status: a note only, e.g. `IO PSI full avg10=17.1 (> 10), disk congested (busy 55.9%, queue 5.1): heavy disk IO`. Ordinary work such as `docker run hello-world` lands here. `io_note=0` disables it. Not forwarded by the client hooks (they act on `warn`/`critical` only) |
| Host CPU PSI `some avg60` >= `cpu_warn` (**off by default**, 0; opt in, e.g. `cpu_warn=90`) | `warn`, **never `critical`**. Sustained shortage only: `avg60` keeps a short build burst from flipping the status. The usual 5 calmer samples apply before it clears. Only the `some` line of the host `/proc/pressure/cpu` counts (a host `full` line, if the kernel shows one, is ignored); per-container CPU throttling (the `containers` tool's `cpu_throttled_pct`) is information only and never raises a warning or changes the status. A load average of 2.46 on 2 cores with `some avg10=84` used to report `ok` with no hint; it now gets the note below |
| A disk's `avail_pct` < 5 (`disk_crit`) | `critical` |
| A disk's `avail_pct` < 10 (`disk_warn`) | `warn` |
| A disk's `inodes_free_pct` < 10 (`inode_warn`) | `warn` (no check where the filesystem reports no inodes, e.g. btrfs) |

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
`swap_band` (2 pp). Inside the band the raw status stays honest (`ok` or `warn`) and a note says so, but the status is held
and the calm count does not advance. This stops flapping around a threshold (measured in a sandbox: 19.9% warn, 21.0% ok for one second,
then warn again, which gave the hook's warn context twice). A band of 0 restores the old behaviour. The band never starts a warning and no
other rule has one.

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
  Without one (a standalone `--check`, or a quiet monitor) they read twice, **2 s** apart, and report that window.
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
that are `visible` and have no `error`: hidden filesystems (`visible: false`) and failed `statvfs` calls are ignored.
Each disk is checked on its own and named in the reason.

For a status other than `ok`, the last reasons are advice lines, one per category that raised, in this order:
memory (*"reduce parallel containers/jobs; earlyoom kills the largest process at ~5% free RAM and ~10% free swap"*),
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

## Threshold tuning

`SYSMON_THRESHOLDS` is a comma-separated list of `key=value` items. All values are percentages (0..100, decimals
allowed). Spaces around items, keys and values are ignored.

| Key | Default | Meaning |
|---|---|---|
| `ram_warn` | 20 | `warn` when RAM available is below this |
| `ram_crit` | 10 | `critical` when RAM available is below this |
| `swap_warn` | 15 | `warn` when swap free is below this |
| `psi_some_warn` | 20 | `warn` when memory PSI `some avg10` is above this |
| `psi_full_crit` | 10 | `critical` when memory PSI `full avg10` is above this, for the host and for each watched cgroup (a stalled cgroup, see [Watching the agent slice](#watching-the-agent-slice)) |
| `io_full_warn` | 20 | `warn` when IO PSI `full avg10` is above this and a disk is congested; `full avg60` above it keeps such a warning while the disk is still congested (warn only). Changed from 10 in 0.5.0; `io_full_warn=10` restores the old limit |
| `io_note` | 10 | Add a note (no status change) when IO PSI `full avg10` is above this, below `io_full_warn`, and a disk is congested; 0 disables the note. Not shown for the same sample as an IO warning, so a value at or above `io_full_warn` never shows |
| `io_busy_min` | 80 | IO PSI counts while a block device is at least this percent busy (utilisation, `io_ticks`); 0 disables this criterion |
| `io_queue_min` | 1 | IO PSI counts while a block device's average queue depth is at least this (decimals allowed, 0..1000); 0 disables this criterion. Both at 0 turn the IO gate off |
| `cpu_note` | 50 | Add a note when host CPU PSI `some avg10` is at or above this; 0 disables the note. Never changes the status |
| `cpu_warn` | 0 (off) | Opt-in: `warn` when host CPU PSI `some avg60` is at or above this; 0 disables the rule (the default, see [CPU pressure](#health-assessment)). Never `critical` |
| `ram_drop_pp` | 15 | Fast-fall rule: `warn` when RAM available fell at least this many percentage points over the window and would reach `ram_warn` within the horizon; 0 disables it. Never `critical` |
| `ram_drop_window_s` | 10 | The window of the fast-fall rule in seconds (1..300) |
| `ram_drop_horizon_s` | 30 | Warn only if, at the current rate, RAM would reach `ram_warn` within this many seconds (1..3600) |
| `psi_fast_window_s` | 2 | Window in seconds of the memory PSI stall rate that clears a memory PSI condition `avg10` still shows after the stalls stopped (0..60); 0 disables it |
| `ram_band` | 2 | Percentage points above `ram_warn`/`ram_crit` that RAM must reach before a RAM warning or critical counts as calmer (0..50); 0 disables the band |
| `swap_band` | 2 | The same for `swap_warn` (0..50) |
| `slice_warn` | 90 | `warn` when a watched cgroup's working set is at least this percentage of its limit (`memory.high`, else `memory.max`); must be below 100 |
| `slice_crit` | 95 | `critical` when the working set is at least this percentage of `memory.max` (only if that is a number); at most 100, and not below `slice_warn` (else both reset to the defaults) |
| `slice_band` | 2 | Percentage points below `slice_warn`/`slice_crit` that the working set must fall before a slice warning or critical counts as calmer (0..50); 0 disables the band |
| `disk_warn` | 10 | `warn` when a visible disk's `avail_pct` is below this |
| `disk_crit` | 5 | `critical` when a visible disk's `avail_pct` is below this |
| `inode_warn` | 10 | `warn` when a visible disk's `inodes_free_pct` is below this |

Parse rules (`Thresholds.Parse`). It never fails hard: a bad item is skipped, keeps that key's default and adds a
warning.

- An item without `=`, an unknown key, a value that is not a finite number, or a value outside 0..100 (0..1000 for `io_queue_min`, 1..300 for `ram_drop_window_s`, 1..3600 for `ram_drop_horizon_s`, 0..50 for the bands (`ram_band`, `swap_band`, `slice_band`), 0..60 for `psi_fast_window_s`) is skipped.
- If the final `ram_crit` is not below `ram_warn`, **both** RAM values reset to their defaults. The same holds for
  `disk_crit` and `disk_warn`.
- In server mode the warnings are logged once at start (`level=warn msg=configuration detail=...`). With `--check`
  they are printed to stderr. A bad `SYSMON_THRESHOLDS` never stops the server and never gives exit code 2.

Choosing values: earlyoom with `-m 5 -s 10` acts below 5% available RAM and below 10% free swap. Keep `ram_crit`
clearly above 5 (the agent needs time to react: the default leaves 5 points) and `swap_warn` above 10. A smaller
VM has fewer MiB per percent, so give it a bigger margin. Example for a 4 GB VM that should warn earlier:

```bash
SYSMON_THRESHOLDS=ram_warn=30,ram_crit=15,swap_warn=25,psi_some_warn=15,psi_full_crit=5,io_full_warn=8,io_note=5,disk_warn=15,disk_crit=7,inode_warn=10,io_busy_min=80,io_queue_min=1,cpu_note=50,cpu_warn=0,ram_drop_pp=15,ram_drop_window_s=10,ram_drop_horizon_s=30,ram_band=2,swap_band=2,psi_fast_window_s=2,slice_warn=90,slice_crit=95,slice_band=2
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

## Disk exclusion

Small system partitions are irrelevant for the workload but always have the least free space: on a Kairos VM the 55 MiB
`/oem` partition was the `min_disk_mount` in every `peaks` result and would dominate the disk rule of `health`. Mounts on
the exclusion list are ignored by the disk rule of `health` (disk-low warn/critical, inode warning and their reasons), by
`min_disk_avail_pct` / `min_disk_mount` and `min_docker_data_avail_pct` of `peaks`, and by the `disks` array of `health`.
The `disk` tool is the full inventory: it still lists every mount, with `excluded: true` on the filtered ones.

- Default: `/oem`, `/boot/efi` and everything below `/boot/efi`.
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
SYSMON_DISK_EXCLUDE=/oem,/boot/efi,/boot/efi/*,/mnt/scratch   # the default plus one more mount
SYSMON_DISK_EXCLUDE=                                          # exclude nothing
```

## Usage and configuration

```
sysmon-mcp                 # stdio transport (the agent spawns it)
sysmon-mcp --http [ADDR]   # HTTP transport; ADDR overrides SYSMON_LISTEN (default tcp://127.0.0.1:8765)
sysmon-mcp --check         # print one health JSON and exit; exit code 1 on critical
sysmon-mcp --version
```

`--version` and `--check` must be the only argument. `--http` takes an optional address (an argument starting with
`--` is not taken as the address). Any other argument is an error.

| Exit code | Meaning |
|---|---|
| 0 | Normal stop (SIGTERM/SIGINT, or stdin EOF in stdio mode); `--check` with status `ok` or `warn`; `--version` |
| 1 | HTTP mode: cannot listen (address in use, path is not a socket, permission denied). `--check`: status is `critical` |
| 2 | Configuration error (bad argument or environment value); the error and the usage text go to stderr |

Environment (the server reads only these, and `NOTIFY_SOCKET`; it never enumerates the environment). An empty
value counts as unset, except for `SYSMON_DISK_EXCLUDE`.

| Variable | Default | Meaning |
|---|---|---|
| `SYSMON_LISTEN` | unset: stdio | `tcp://127.0.0.1:8765`, `tcp://[::1]:8765`, `tcp://localhost:8765`, `unix:///run/sysmon/sysmon.sock` or a bare absolute path. Only IP literals and `localhost` (no DNS). Setting it enables HTTP mode. Unix paths are at most 107 bytes. |
| `SYSMON_SOCKET_MODE` | `660` | Octal mode of the Unix socket file, `0`..`0777`; anything else is a configuration error (exit 2) |
| `SYSMON_TOKEN` | unset | Optional bearer token; every HTTP request must send `Authorization: Bearer <token>`. Never logged. |
| `SYSMON_ALLOWED_HOSTS` | unset | Comma-separated host names or IP addresses, without port or wildcard, that are accepted in the `Host` header in addition to the defaults; see [Security](#security). A bad entry is a configuration error (exit 2). |
| `SYSMON_INTERVAL_MS` | `1000` | Sampling interval; numbers are clamped to 200..60000; a non-number is a configuration error |
| `SYSMON_LOG_LEVEL` | `info` | `debug` / `info` / `warn` / `error` (case-insensitive); anything else is a configuration error |
| `SYSMON_THRESHOLDS` | built-in | See [Threshold tuning](#threshold-tuning) |
| `SYSMON_DISK_EXCLUDE` | `/oem,/boot/efi,/boot/efi/*` | Mount points that `health` and `peaks` ignore; see [Disk exclusion](#disk-exclusion). **Unlike the other variables an empty value counts**: it excludes nothing. An entry that is not an absolute path is a configuration error (exit 2). |
| `SYSMON_WATCH_CGROUPS` | empty: nothing watched | Comma-separated cgroups to watch next to the host: an absolute path below the cgroup2 root (`/user.slice/user-1001.slice`) or a systemd slice name (`user-1001.slice`, expanded the systemd way; `-.slice` is the root). Anything else (`foo.service`, a `..` segment) is dropped with one warning at startup, never an error. See [Watching the agent slice](#watching-the-agent-slice). |
| `STATE_DIRECTORY` | set by systemd | Directory of `events.jsonl` (with `StateDirectory=`; the first entry if several). Wins over `SYSMON_STATE_DIR`. See [Event history](#event-history). |
| `SYSMON_STATE_DIR` | unset: events in memory only | Absolute path of the state directory for `events.jsonl` when systemd does not set `STATE_DIRECTORY`; a relative path is a configuration error (exit 2). A directory that is missing or not writable is not an error: one `warn`, then memory only. |
| `NOTIFY_SOCKET` | set by systemd | sd_notify: `READY=1` once the listener is bound (or, in stdio mode, once the transport starts) and `STOPPING=1` when shutdown begins. A path or `@abstract` name; unset means no notification. |

The commands the `earlyoom` tool runs (`systemctl`, `journalctl`) get a copy of the environment without `NOTIFY_SOCKET`, `WATCHDOG_USEC`, `WATCHDOG_PID`, `LISTEN_PID`, `LISTEN_FDS` and `LISTEN_FDNAMES`, so a child cannot send sd_notify datagrams (with `NotifyAccess=main` systemd logs "Got notification message from PID ..., but reception only permitted for main PID") or take over the service's sockets. Everything else is passed on unchanged.

**Logs** go to stderr only, as logfmt: `ts=... level=... msg=... key=value`. At `info` every handled request is
one line with these fields (absent values are omitted):

| Field | Meaning |
|---|---|
| `transport` | `tcp`, `unix` or `stdio` |
| `http_method`, `path` | HTTP only |
| `mcp_protocol_version` | the `MCP-Protocol-Version` request header, if sent |
| `rpc_method` | the JSON-RPC method |
| `client` | `name/version` from `_meta` `io.modelcontextprotocol/clientInfo` (modern) or from the `initialize` params (legacy; only that one request carries it) |
| `era`, `version` | the chosen era (`modern`/`legacy`) and protocol version |
| `status` | HTTP status; `-` on stdio |
| `error_code` | JSON-RPC error code, if any |
| `duration_ms` | handling time |

Other `info` lines: `starting`, `listening`, `subscription opened` / `subscription closed`
(`kind=modern_listen|legacy_stream|legacy_stdio`, `subscriber`, `reason=client_closed|cancelled|overflow|shutdown`),
`push` (`kind`, `subscriber`, `status`) and `stopped`. A real line from the published binary:

```
ts=2026-12-10T09:15:50.197Z level=info msg=request transport=tcp http_method=POST path=/mcp mcp_protocol_version=2026-07-28 rpc_method=tools/call client=curl-test/1.0 era=modern version=2026-07-28 status=200 duration_ms=0
```

### Client hooks (`--hook`)

`sysmon-mcp --hook <claude|copilot> <pre-tool-use|post-tool-use>` is a one-shot for a client's tool-call hooks. It reads
the hook JSON on stdin, asks the **running service** (`SYSMON_LISTEN`, default `tcp://127.0.0.1:8765`; `SYSMON_TOKEN`, or
the file named by `SYSMON_TOKEN_FILE`) for `health` (and, after a tool, sometimes `earlyoom`), and prints one JSON object
or nothing.

- `ok`: no output. `warn`: a short context text (Claude before the tool, Copilot after it), repeated only when the status
  changes or after `SYSMON_HOOK_REPEAT_S` seconds (default 120; state under `$XDG_RUNTIME_DIR/sysmon-hook/`).
- `critical`: a shell command that **runs** something heavy (default: docker, podman, make, cargo, dotnet build/test, npm, ...)
  is denied with the reasons; any other tool gets the context text. "Runs" means command position: the command line is
  cut into its simple commands at `;`, `&&`, `||`, `|`, `&`, newlines, `(`, `$(` and backticks (text inside quotes does
  not split and is never a command), leading `VAR=value` assignments and wrappers (`sudo` with its options, `env`,
  `time`, `nice`, `ionice`, `timeout <duration>`, `nohup`, `exec`, `command`, `xargs` with options) are skipped, and the
  default pattern must match at the start of what is left. So `cd x && docker build .`, `sudo -E docker run x`,
  `FOO=1 make -j8`, `ls | xargs docker rm` and `echo $(docker ps -q)` (a command substitution is a command) are denied;
  `echo docker is great`, `git commit -m "make it work"` and `grep -r "npm install" .` are not (a live finding: the
  earlier unanchored match refused `echo docker is great` at `critical`). `bash -c '...'` is looked into. It is a
  heuristic lexer, not a shell: it never throws and only the first 8 KiB are examined.
- After a tool, an earlyoom kill from the last 120 s that was not reported yet is explained once. Every post hook (Claude
  and Copilot) first asks `health`, which is fast (normally 8-24 ms). The `earlyoom` tool reads the journal (about 0.4 s
  before v0.3.3, from the follower's memory since), so the post hook calls it **only when it can matter**. `health`
  carries `last_kill_at`, the newest kill the server's journal follower knows: the post hook calls `earlyoom` whenever that
  is newer than the last kill the hook reported and within the last 120 s, **whatever the status** (so a background
  container killed during a long command is not missed). When `last_kill_at` is absent (an older server, or the follower is
  not running) the earlier gate applies: the health status is not `ok`, or a hook saw a non-ok status within the last 120 s
  (kills usually happen while the status is critical or shortly before it recovers). Every hook, pre or post, of either
  client, records "non-ok seen at" in its state file. With no new kill (or ok health and no recent non-ok on the fallback),
  the post hook makes one fast call and prints nothing. The explanation names the victim and, when known, who it was, for
  example `earlyoom killed "bash" (pid 4978, 1661 MiB, uid 0 root, parent "containerd-shim", container eff86e7b774b) at ...`;
  unknown parts are left out (the unit stands in for a missing container id). Process and unit names are untrusted text: they are quoted, with `"` and `\` escaped and control and invisible characters removed. A kernel kill is told apart: `the kernel killed "python" (pid 23508, 203 MiB, uid 0 root, container 6782d927aa7e) because its container hit its memory limit (200 MiB); this is not a bug in the code: raise the container's --memory or reduce what runs in it.` (a memcg kill of a cgroup that is not a container says `its cgroup` and advises the `MemoryMax` limit; the limit is left out when unknown), and a global one `the kernel OOM killer killed "foo" (...) at ... because the machine ran out of memory; this is not a bug in the code. Reduce parallelism and retry.` Claude's post hook uses `health` only for this gating and
  injects no warn context (Claude gets it before the tool); Copilot's post hook injects it, throttled as above.
- A CPU warning (`cpu_warn`, off by default) is a plain `warn`: it only adds context text and can never make a hook deny, because CPU is never `critical`.
- Fail open: a timeout, a refused connection or a bad reply gives empty stdout, one line on stderr and **exit code 0,
  always** (Copilot fails closed on a non-zero preToolUse exit). The `earlyoom` call has its own budget; if it times out or
  fails, the rest of the post hook (for example Copilot's warn context) is still printed and one line goes to stderr.

| Hook variable | Default | Meaning |
|---|---|---|
| `SYSMON_HOOK_TIMEOUT_MS` | `1000` | Deadline of the `health` call (connect, send and receive together). Normal calls take about 10 ms; the default only matters when the service is slow, as it can be under heavy memory pressure (it exceeded the earlier 300 ms in 3 of about 30 samples at `critical`). |
| `SYSMON_HOOK_EARLYOOM_TIMEOUT_MS` | `2000` | Separate deadline of the `earlyoom` call (journal lookup). |
| `SYSMON_HOOK_REPEAT_S` | `120` | How long a repeated `warn` is held back; `0` repeats every time. |
| `SYSMON_HOOK_HEAVY` | built-in regex | Which shell commands a `critical` status denies. A custom pattern is applied **unanchored to each simple command** (after the segment split and with assignments and wrappers stripped, see above), not to the whole line and not only at its start: anchor it with `^` if it must match the program name (`^(docker|zip)\b`). A pattern that does not compile falls back to the default. |
| `SYSMON_TOKEN_FILE` | unset | File holding the bearer token (at most 4 KiB). |

The Copilot payload shape (`toolName`, `toolArgs` as an object or a JSON string) is taken from the documentation. It was
not captured directly, but a live `copilot -p` shell call was denied by the installed policy hook (see
[Client hooks, measured live](#client-hooks-measured-live)).

The hooks are the main way a health warning reaches an agent, because no tested client opens a push stream (see
[Observed client behavior](#observed-client-behavior)). The push path stays for clients that do subscribe.

#### Installing the hooks

Two ready-made configs are in [`deploy/hooks/`](deploy/hooks). They run `/usr/local/bin/sysmon-mcp --hook ...` with a
client-side timeout of 5 s as a backstop (the hook's own deadlines are 1 s for `health` and 2 s for `earlyoom`, so 3 s at most plus the 1 s stdin guard, under the 5 s; it always exits 0). Install them as the
machine-wide, agent-proof locations of the clients:

```bash
sudo install -D -m 0644 -o root -g root deploy/hooks/claude-managed-settings.json /etc/claude-code/managed-settings.d/50-sysmon-mcp.json
sudo install -D -m 0644 -o root -g root deploy/hooks/copilot-policy.json /etc/github-copilot/policy.d/sysmon-mcp.json
```

- **Claude Code** reads managed settings from `/etc/claude-code/managed-settings.json` and the drop-ins in
  `/etc/claude-code/managed-settings.d/*.json` (merged alphabetically); a user's `disableAllHooks` cannot switch managed
  hooks off. The config hooks `PreToolUse`, `PostToolUse` and `PostToolUseFailure` for every tool (`matcher` `*`).
- **Copilot CLI** loads policy hooks from `/etc/github-copilot/policy.d/*.json`; each file must be owned by root and not be
  group- or world-writable. They cannot be disabled. The config hooks `preToolUse` and `postToolUse`.
- The binary must be at `/usr/local/bin/sysmon-mcp`; change the path in both files otherwise. The files install the hooks
  for every user of the machine.

**Token.** The files are world-readable, so they never contain a token. If the service has a token, put the same token
alone into a file the agent user can read but not change, for example `/usr/local/etc/sysmon-mcp-hook.token`
(`root:<agent group>`, mode 0640), and give the hook the path in `SYSMON_TOKEN_FILE`: for Claude Code with an env prefix in
the command string (the command runs in a shell), for Copilot CLI in the `env` field:

```json
{ "type": "command", "command": "SYSMON_TOKEN_FILE=/usr/local/etc/sysmon-mcp-hook.token /usr/local/bin/sysmon-mcp --hook claude pre-tool-use", "timeout": 5 }
{ "type": "command", "bash": "/usr/local/bin/sysmon-mcp --hook copilot pre-tool-use", "env": { "SYSMON_TOKEN_FILE": "/usr/local/etc/sysmon-mcp-hook.token" }, "timeoutSec": 5 }
```

Set it only if the file exists: a `SYSMON_TOKEN_FILE` that cannot be read makes the hook fail (fail open: no context, exit
0). The same way, pass `SYSMON_LISTEN` if the service listens elsewhere than `tcp://127.0.0.1:8765`. The service itself
never reads `SYSMON_TOKEN_FILE`. On Kairos the bundle does all of this at boot, opt-in: see
[Kairos](#kairos-immutable-os).

## Build

Requirements: the .NET SDK pinned in [`global.json`](global.json) (`10.0.400`, `rollForward: latestPatch`, so any
`10.0.4xx` works), `clang` and `zlib1g-dev` (the Native AOT toolchain).

```bash
dotnet publish src/SysMon/SysMon.csproj -c Release -r linux-x64     # also linux-arm64
```

The binary is `src/SysMon/bin/Release/net10.0/linux-x64/publish/sysmon-mcp` (next to a `.dbg` symbol file that you
do not need to ship). The build has zero warnings (warnings are errors) and no reflection-based JSON.

Measured on x64 (approximate): binary **4.6 MiB** (4,787,592 bytes, with the hook regex), idle **RSS about 7 MB** (HTTP mode, a few seconds after
start, no clients). `--version` prints `0.8.0`, plus `+<git commit>` when built in a git checkout. The images and bundles built by CI carry it too; a local `docker build` can pass `--build-arg SOURCE_REVISION=$(git rev-parse HEAD)` (without it the bare version is printed).

```bash
dotnet test        # unit tests (xUnit, Microsoft.Testing.Platform)
```

Prebuilt `linux-x64` and `linux-arm64` binaries are attached to each
[GitHub Release](https://github.com/felegy/sysmon-mcp/releases) as `sysmon-mcp-<version>-linux-<arch>.tar.gz`,
together with `SHA256SUMS`. Verify a download with `sha256sum -c --ignore-missing SHA256SUMS` and
`gh attestation verify <tarball> --repo felegy/sysmon-mcp` (build provenance).

## Container image

```bash
docker build -t sysmon-mcp .
```

Or pull the multi-arch (amd64, arm64) image from GitHub Container Registry:
`docker pull ghcr.io/felegy/sysmon-mcp:<tag>`. Tags: `edge` and `sha-<short>` follow `main`; a release `vX.Y.Z` gets
`X.Y.Z`, `X.Y` and `latest`.

The Kairos bundle (the binary and a yip file, see [Kairos](#kairos-immutable-os)) is a separate multi-arch package,
`ghcr.io/felegy/sysmon-mcp-bundle:<tag>`, with the same tags.

Two stages: `mcr.microsoft.com/dotnet/sdk:10.0-noble-aot` (clang and zlib preinstalled) builds the binary, and
`mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled` (Ubuntu 24.04, no shell, no package manager) runs it. There is
no `-aot` runtime-deps tag for .NET 10, so the plain chiseled tag is the base. It runs as the non-root `app` user
(uid 1654). The image is about 26 MB. There is no `HEALTHCHECK` on purpose: `--check` exits 1 when the host is
critical, which would mark a working container unhealthy.

```bash
docker run -i --rm sysmon-mcp                                   # MCP over stdio
docker run --rm -e SYSMON_LISTEN=tcp://0.0.0.0:8765 -p 127.0.0.1:8765:8765 sysmon-mcp   # HTTP
```

**Keep the published port on loopback** (`127.0.0.1:`). The server inside must listen on `0.0.0.0` to be reachable,
and a plain `-p 8765:8765` would expose it to the network. Use `SYSMON_TOKEN` if other local users matter.
Clients that use another name than `localhost` (such as `host.docker.internal`, a container name or the machine's IP) get
`403` until that name is listed in `SYSMON_ALLOWED_HOSTS`.

Limitations inside a container:

- `/proc/meminfo`, PSI and zram describe the **host** (the numbers are right).
- `top_memory_processes` only sees the container's own PIDs.
- `earlyoom` reports `active: "unknown"` (no `systemctl`, no journal, and the host's earlyoom process is not visible).

For the real VM use case, run the binary as a systemd service (below).

Getting the binary out of the image, for example for a VM image build:

```dockerfile
COPY --from=sysmon-mcp /app/sysmon-mcp /opt/sysmon/sysmon-mcp
```

```bash
docker create --name sysmon-extract sysmon-mcp
docker cp sysmon-extract:/app/sysmon-mcp ./sysmon-mcp
docker rm sysmon-extract
```

## Deployment (systemd)

Files: [`deploy/systemd/sysmon-mcp.service`](deploy/systemd/sysmon-mcp.service) and
[`deploy/sysusers.d/sysmon.conf`](deploy/sysusers.d/sysmon.conf).

Install:

```bash
sudo install -d -m 0755 -o root -g root /opt/sysmon
sudo install -m 0755 -o root -g root sysmon-mcp /opt/sysmon/sysmon-mcp
sudo install -m 0644 deploy/systemd/sysmon-mcp.service /etc/systemd/system/sysmon-mcp.service
sudo systemctl daemon-reload
sudo systemctl enable --now sysmon-mcp
```

Optional, for Claude Code and Copilot CLI on this machine (see [Installing the hooks](#installing-the-hooks), including the
token file):

```bash
sudo install -D -m 0644 -o root -g root deploy/hooks/claude-managed-settings.json /etc/claude-code/managed-settings.d/50-sysmon-mcp.json
sudo install -D -m 0644 -o root -g root deploy/hooks/copilot-policy.json /etc/github-copilot/policy.d/sysmon-mcp.json
```

The hook configs expect the binary at `/usr/local/bin/sysmon-mcp`; with the `/opt/sysmon` path above, edit the command in
both files.

Verify:

```bash
systemctl status sysmon-mcp
journalctl -u sysmon-mcp -n 20 -o cat
curl -s -H 'Content-Type: application/json' -H 'MCP-Protocol-Version: 2026-07-28' -H 'Mcp-Method: server/discover' \
  -d '{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}' \
  http://127.0.0.1:8765/mcp
/opt/sysmon/sysmon-mcp --check
```

**State.** `StateDirectory=sysmon-mcp` (mode 0700) gives the service a writable directory for the [event history](#event-history),
`/var/lib/private/sysmon-mcp` with `DynamicUser=yes`; systemd creates it, hands it to the dynamic user and keeps it across
restarts and reboots. It is the only writable path (`ProtectSystem=strict`).

**TCP or Unix socket.** The unit ships with the TCP variant active: `SYSMON_LISTEN=tcp://127.0.0.1:8765`,
`DynamicUser=yes`, `SupplementaryGroups=systemd-journal`. The Unix socket variant is a commented block in the unit.
It needs a static `sysmon` user, `Group=<agent group>` (so the agent can connect but not stop the service),
`RuntimeDirectory=sysmon` with mode 0750, and `SYSMON_LISTEN=unix:///run/sysmon/sysmon.sock`. Only that variant
needs the sysusers.d snippet (`u sysmon - ...`):

```bash
sudo install -m 0644 deploy/sysusers.d/sysmon.conf /etc/sysusers.d/sysmon.conf
sudo systemd-sysusers
```

**Hardening.** The spec lines: `NoNewPrivileges`, empty `CapabilityBoundingSet`, `ProtectSystem=strict`, `ProtectHome`,
`PrivateTmp`, `PrivateDevices`, `ProtectKernelModules`, `ProtectControlGroups`,
`RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX`, plus `OOMScoreAdjust=-500`, `MemoryMax=128M`,
`Restart=on-failure`. Extra lines, none of which touch `/proc`, `/sys`, the journal or `systemctl`:

| Line | Reason |
|---|---|
| `ProtectKernelTunables`, `ProtectKernelLogs`, `ProtectClock`, `ProtectHostname` | the service never changes them |
| `LockPersonality`, `RestrictNamespaces`, `RestrictRealtime`, `RestrictSUIDSGID` | not needed |
| `MemoryDenyWriteExecute` | Native AOT has no JIT, so no writable+executable mappings |
| `SystemCallArchitectures=native`, `SystemCallFilter=@system-service`, `SystemCallErrorNumber=EPERM` | only normal service syscalls |
| `UMask=0077` | files and sockets private by default (the socket mode is set explicitly) |

`systemd-analyze security sysmon-mcp` gave roughly 1.7 (OK) when the unit was written (checked in a container,
approximate, not re-measured for this README).

**Do not** add `ProcSubset=pid` or `ProtectProc=invisible`: they hide `/proc/meminfo`, `/proc/pressure`, `/proc/vmstat`
and other users' processes. **Do not** add the `docker` group: it is root-equivalent.

**Token.** Do not put `SYSMON_TOKEN` in the unit with `Environment=`: unit files are world-readable and the
environment of a service is exposed to unprivileged clients (systemd.exec(5) warns that environment variables are
unsuitable for secrets). Use a root-owned file with mode 0600 instead:

```ini
# /etc/sysmon-mcp.env  (root:root, 0600)  contains:  SYSMON_TOKEN=...
# in a drop-in (systemctl edit sysmon-mcp):
[Service]
EnvironmentFile=/etc/sysmon-mcp.env
```

The service manager reads `EnvironmentFile=` itself, before the process starts, so the file needs no access for the
dynamic user (systemd.exec(5): it is read "before any file system changes"). `LoadCredential=` would be better still,
but the server reads the token only from `SYSMON_TOKEN`.

**Verified on a test VM** (2026-12-10): Ubuntu 24.04.5 built as an immutable Kairos image, kernel 7.0, systemd 255,
8 GB RAM, 3.9 GiB zram swap, earlyoom `-m 5 -s 10`, 2 CPUs. The unit from this repo was installed unchanged; a drop-in
only moved `ExecStart` to `/usr/local/bin` (see Notes below).

| Check | Result |
|---|---|
| `systemd-analyze verify` | clean, for both variants |
| `systemd-analyze security sysmon-mcp` | 1.7 OK, for both variants |
| `Type=notify` start | `active (running)` in about 0.4 s, so `READY=1` arrived; `systemctl restart` logs `msg=stopped reason=signal` and starts again in 0.1 s |
| Memory | RSS 6.7 MB idle; `MemoryPeak` 8.5 MB during the pressure test; under the worst local client load it stays near 19 MB (see below) |
| `ProtectControlGroups` | `/proc/<pid>/cgroup` stays readable: `top_memory_processes` reports `/system.slice/docker-<id>.scope` and `container_id` equal to the `docker run` ID |
| Journal with `DynamicUser` + `systemd-journal` | readable: the `earlyoom` tool returns the last 10 lines |
| `systemctl is-active earlyoom` with `DynamicUser` | **fails** on this VM (see Notes); the tool falls back to `/proc` and reports `active` |
| `SystemCallFilter`, `MemoryDenyWriteExecute` | enforced by systemd with no failure in any test |
| Unix socket variant | `/run/sysmon` is `0750 sysmon:<agent group>`, the socket `0660`; the agent user connects, another user without the group cannot; no TCP listener; `systemctl is-active` works with the static user |
| Agent user stops the service | refused (`Interactive authentication required`) |
| `tests/integration.sh` against the installed binary, as the agent user | 56/56 |
| `tests/pressure.sh`, 10 x 900 MiB | see below |

Pressure test (10 hogs of 900 MiB, incompressible data, 120 s):

| Time (UTC) | Event |
|---|---|
| 12:14:00 | hogs start |
| 12:14:35.04 | `warn` push on both streams ("RAM available 17.7% (< 20%)") |
| 12:14:36.03 | `critical` push ("RAM available 8.3% (< 10%)") |
| 12:15:06 | first earlyoom kill (SIGTERM, SIGKILL 6 s later), RAM 3.9%, swap 7% free |
| 12:15:13 to 12:16:37 | four more earlyoom kills, all of them hogs |

The agent had about **30 s between the `critical` push and the first kill**. Minimum available RAM was 1.5% and swap
reached 0%. The kernel OOM killer never ran (`oom_kill 0`). The service stayed up (`NRestarts=0`) and answered every
health sample; under pressure the sampling interval stretched from 1 s to 1 to 1.8 s.

`MemoryMax` test: 64 parallel clients, each posting a 1 MB body in a loop for 30 s, as the agent user. This is the
worst load a local client can create within the per-request limits (64 connections x 1 MB).

| Server version and setting | Result |
|---|---|
| no body budget, `MemoryMax=64M` (the unit) | all 4813 requests answered; `MemoryPeak` 67.8 MB, `memory.events max` 3122, no OOM kill; 38.2 MB swap peak: at the cap the kernel swaps the service out |
| no body budget, `MemoryMax=16M` | all 4021 requests answered, slower; still swapping, no kill |
| no body budget, `MemoryMax=16M`, `MemorySwapMax=0` | OOM-kill loop: 13 kills and restarts in 30 s, 343 of 6523 requests answered; `Restart=on-failure` brought it back each time within about 2 s |
| 8 MiB body budget, `MemoryMax=64M` | 4781 answered, 104 got 503; peak still about 61 MB (anonymous memory: 1 MB arrays piling up on the large object heap), 10.5 MB swap peak |
| 8 MiB body budget + pooled body buffers (current), `MemoryMax=64M` | 4769 answered, 86 got 503; peak **19 MB**, cap never reached, no swap; `health` answers in 10 to 40 ms during the load |
| current, 64 connections that announce 1 MB and never send it | no memory growth (peak 19 MB) |

Do not add `MemorySwapMax=0`: if the cap is ever reached, it turns swapping into a restart loop.

**The service's own memory and the GC budget** (issue #57). `health` reports `server_rss_mib` (VmRSS) and
`server_rss_peak_mib` (VmHWM) of the server process from `/proc/self/status` (only that file; never `cmdline` or
`environ`), and `peaks` reports `max_server_rss_mib`, the largest RSS the monitor saw in the window. Without a
cap the .NET GC sizes its gen0 budget from the CPU cache size, and on some VMs that is about 135 MiB: the process then
piles up garbage (a few requests that scan `/proc`, or just the monitor's ticks over time) up to 143 MiB RSS before the
first collection. That is not a leak, but it is above `MemoryMax=128M`, and it happens in every run mode that has no
cgroup limit (a manual run, `docker run` without `--memory`, `--hook` and `--check` processes, hosts without systemd).

The binary bakes the fix in, so no run mode needs an environment variable: `SysMon.csproj` sets
`<RuntimeHostConfigurationOption Include="System.GC.Gen0MaxBudget" Value="4194304" />` (4 MiB, decimal bytes), which the
Native AOT build embeds. Each candidate was tried on the published binary under `top_memory_processes` calls in a loop
for 30 s (8 CPUs, 15 GiB, no cgroup limit). The sandbox's own default budget is small (L3 8 MiB), so the large budget of
the VM was emulated with `DOTNET_GCgen0size=8000000` (hex for 128 MiB; control: 142 MiB). A baked setting is tried
under that variable, so "works" means it beat the emulated 128 MiB budget:

| Variant (published binary) | RSS at start | after 10 s | after 30 s | VmHWM | 5 `health` calls |
|---|---|---|---|---|---|
| default (this host, small L3) | 14 | 19 | 19 | 19 | 1.5 to 2.1 ms |
| env `DOTNET_GCgen0size=400000` (4 MiB, hex) | 14 | 18 | 18 | 18 | 1.6 to 2.0 ms |
| emulated VM: env `DOTNET_GCgen0size=8000000` (128 MiB) | 14 | **142** | **142** | 142 | 1.5 to 1.8 ms |
| env `DOTNET_GCgen0size=0x8000000` (`0x` prefix) | 14 | 18 | 19 | 19 | setting ignored (small default) |
| env `DOTNET_GCConserveMemory=5` / `DOTNET_gcConcurrent=0` / `DOTNET_GCgen0MaxBudget=400000` | 14 | 18 / 18 / 18 | 19 / 18 / 19 | 19 / 18 / 19 | about 1.6 ms (small default host) |
| baked `System.GC.Gen0Size=134217728` (no env) | 14 | 18 | 18 | 18 | not honored (a 128 MiB budget would reach 142) |
| baked `System.GC.Gen0Size=0x8000000` / `=8000000` (no env) | 16 / 14 | 18 / 18 | 18 / 20 | 18 / 20 | not honored either |
| **baked `System.GC.Gen0MaxBudget=4194304`** over the emulated 128 MiB budget | 14 | **18** | **18** | 18 | 1.9 to 2.6 ms |
| baked `Gen0MaxBudget=1048576` (1 MiB), same emulation | 14 | 15 | 15 | 15 | 1.8 to 2.1 ms |
| baked `Gen0MaxBudget=8388608` (8 MiB), same emulation | 14 | 22 | 22 | 22 | 1.5 to 1.9 ms |
| baked `Gen0MaxBudget=16777216` (16 MiB), same emulation | 14 | 31 | 35 | 35 | 1.6 ms |
| baked `System.GC.HeapHardLimit=67108864` (64 MiB), same emulation | 14 | 31 | 31 | 31 | 1.6 to 2.3 ms |
| baked `System.GC.ConserveMemory=5`, same emulation | 14 | 142 | 143 | 143 | no effect on gen0 |
| baked non-concurrent GC (`ConcurrentGarbageCollection=false`), same emulation | 14 | 142 | 142 | 142 | no effect on gen0 |

`Gen0MaxBudget` is the lever that works: it caps the budget whatever the cache-derived minimum is, it costs no
latency (the throughput stayed at 2400 to 2700 calls in 30 s with every value; a `health` call answers in 2 ms) and,
unlike a hard heap limit, it cannot make the process throw `OutOfMemoryException` in a burst. 4 MiB is the same budget
the issue measured with `DOTNET_GCgen0size=400000`, with a few MiB of margin over 1 MiB. Since the baked cap already
beats a 128 MiB budget, the units do **not** set `DOTNET_GCgen0size` (it would add nothing).

Pitfalls: the `DOTNET_GC*` variables take **hex without a `0x` prefix** (`400000` is 4 MiB; with `0x` the value is
silently ignored); the baked `runtimeconfig` knobs are decimal. An explicit `DOTNET_GCgen0size` still overrides the
default minimum but the baked cap wins over it. `tests/integration.sh` runs the published binary for 20 s under
`top_memory_processes` calls twice at once, once with no GC variable and once with the emulated 128 MiB budget, and
requires VmHWM below 40 MiB (measured 13 to 18 MiB).

Allocation per monitor tick (1 s) and per call, measured with `GC.GetAllocatedBytesForCurrentThread` on a host with 28
processes and 277 mounts (a real VM has far fewer mounts):

| | before | after |
|---|---|---|
| one monitor tick (memory, three PSI files, vmstat, diskstats, containers) | 125 KB | 41 KB |
| `top_memory_processes` call (28 PIDs) | 519 KB | 110 KB |
| disk list refresh (every 10 s: 2 mountinfo reads and parse) | 982 KB | 773 KB |

Every `/proc` file read used `File.ReadAllText`, which allocates about 15 KB of stream and reader buffers per call; it
is now a read into a pooled buffer, so only the result string is allocated (`ProcFs.ReadText`). The remaining big
allocators are the mountinfo parser (`Split` per line, a string per field, twice per refresh), the per-device
`DirectoryInfo` enumeration in the diskstats filter (22 KB per tick) and the per-PID string and record per scan; a span
based mountinfo parser and a status reader that skips unwanted lines without strings would be the next step.

Notes from the VM:

- **`dbus-daemon` refuses `DynamicUser` clients.** Under `DynamicUser=yes` (even with no other hardening),
  `systemctl is-active earlyoom` fails with "Failed to retrieve unit state: Transport endpoint is not connected".
  Authentication succeeds, then `dbus-daemon` closes the connection at `Hello`, where it looks up the client's user and
  groups. It does the same for any UID it cannot resolve (a UID with no passwd entry, run with `setpriv`, fails the same
  way; `nobody` works). The dynamic user resolves everywhere else, also for `messagebus` in a service, and a
  `ReloadConfig` does not help, so the lookup fails only inside `dbus-daemon`, most likely because nss-systemd does not
  resolve dynamic users in the bus daemon itself. This is stock Ubuntu 24.04 (`dbus-daemon` 1.14.10, systemd 255), not
  specific to the test image; systems running `dbus-broker` may behave differently (not tested). The `earlyoom` tool
  therefore accepts only real unit states from systemctl and otherwise checks `/proc` for an `earlyoom` process.
- **Immutable images (Kairos).** `/usr` is read-only; `/usr/local` is writable, so the binary went to
  `/usr/local/bin` with this drop-in (`/etc/systemd/system/sysmon-mcp.service.d/path.conf`):

  ```ini
  [Service]
  ExecStart=
  ExecStart=/usr/local/bin/sysmon-mcp --http
  ```

  `/etc` is rebuilt on every boot except a few persistent paths such as `/etc/systemd`. `/etc/sysusers.d` did not
  exist and is not persistent there, so install the sysusers.d snippet (and the binary) from the image build rather
  than by hand.
- **The agent user cannot read the system journal** (`journalctl` hides it without error unless the user is in `adm`
  or `systemd-journal`). The agent sees earlyoom kills only through the `earlyoom` tool, which reads the journal as the
  service.

### Operator note: protect agent processes from earlyoom

In live tests earlyoom killed AI agent processes (`claude`, `codex`, `copilot`) as well as the real memory hogs.
sysmon-mcp cannot prevent this. It only reports kills (`earlyoom` tool) and the hook explains them afterwards. What
earlyoom kills is set in earlyoom's own options:

- `--avoid REGEX`: processes whose name matches are the last choice. `--prefer REGEX`: they are the first choice.
- The regex is matched against the process name, `/proc/<pid>/comm` (at most 15 characters), not the command line.

On Debian and Ubuntu set the options in `/etc/default/earlyoom` (the unit reads it as `EARLYOOM_ARGS`), then run
`systemctl restart earlyoom`. Some distributions ship a default `--avoid` list in that file. Keep it and add to it
instead of replacing it, since earlyoom uses one avoid regex, and keep the other options already in the file (`-r`,
`-m` and `-s` here). The default list from a test VM, extended with the agents:

```
EARLYOOM_ARGS="-r 3600 -m 5 -s 10 --avoid '^(systemd.*|[(]sd-pam[)]|sshd|dbus-.*|dockerd|containerd.*|cloudflared|warp-svc|tmux: server|claude|codex|copilot)$'"
```

Check the file first: your defaults may differ.

On an immutable system such as [Kairos](#kairos-immutable-os), `/etc/default/earlyoom` is regenerated at every boot
(the file on the test VM had the boot time as its modification time), so a manual edit is lost at the next reboot. Set
the earlyoom arguments in the node's cloud-config, the place that writes that file, instead.

An avoid list on `claude` alone is not enough: Claude Code processes also show up under thread-like names. The kills
observed were named `claude`, `MainThread` and `2.1.341` (a version string). Avoiding `MainThread` or a version pattern
would protect other programs too, and a regex wide enough to cover the agent can also shield a real hog.

A `--prefer` list for the usual hogs (for example `^(java|node|python3?|bash)$`) steers earlyoom to them, but it is
broad: `node` and `bash` also name the agent's tools and shells. Prefer the specific hogs of your workload, or run them
in containers and let those be the victims. Whatever you choose, check the result with the `earlyoom` tool after a kill.

### Kairos (immutable OS)

On an immutable [Kairos](https://kairos.io) the unit and the binary cannot live in `/usr` or `/etc`. The `run://`
bundle `ghcr.io/felegy/sysmon-mcp-bundle` puts the binary into `/usr/local/bin` and a yip file into
`/usr/local/cloud-config`, which writes the unit and starts the service at every boot:

```bash
sudo kairos-agent install-bundle run://ghcr.io/felegy/sysmon-mcp-bundle:0.8.0
```

The event history (`events.jsonl`) is kept in `/usr/local/var/lib/sysmon-mcp` (persistent), because `/var/lib` is not
persistent on Kairos. The boot step writes a systemd mount unit (`var-lib-private-sysmon\x2dmcp.mount`, a bind mount onto
`/var/lib/private/sysmon-mcp`) and a drop-in `sysmon-mcp.service.d/50-kairos-state.conf` with
`RequiresMountsFor=/var/lib/private/sysmon-mcp` into `/etc/systemd/system`. `/etc/systemd` IS persistent on Kairos, so from the
next boot on, systemd itself starts the service (which it does early, before any yip stage) only after the mount is in
place. On the first boot after installing or upgrading the bundle the service may already run from the previous unit; the
boot step then restarts it once. After upgrading from 0.4.0, one reboot applies this. Verify with
`findmnt /var/lib/private/sysmon-mcp`, `systemctl show sysmon-mcp -p RequiresMountsFor`, the startup log line
`events=persistent` and `persistent: true` in the `events` tool; the history must survive a second reboot. Details are in
the bundle README.

A `run://` bundle, not `container://`: the latter fails on the read-only `/usr` and rewrites the modes of existing
directories (details in the bundle README).

**Client hooks (opt-in).** The bundle also stores the two hook configs under `/usr/local/share/sysmon-mcp/hooks/`. If
`/usr/local/etc/sysmon-mcp.env` has the line `SYSMON_HOOKS=1`, a second boot step (not in recovery mode) installs them as
`/etc/claude-code/managed-settings.d/50-sysmon-mcp.json` and `/etc/github-copilot/policy.d/sysmon-mcp.json` (root:root 0644).
`/etc` is rebuilt at every boot, so removing the line and rebooting removes them. The step reads only that line and the
`SYSMON_LISTEN` line of the env file. If `/usr/local/etc/sysmon-mcp-hook.token` exists (you create it: owner root, group
the agents' group, mode 0640, the same token as `SYSMON_TOKEN`), the step adds `SYSMON_TOKEN_FILE` to the hook commands.
Details in the bundle README.

Offline install, configuration (`/usr/local/etc/sysmon-mcp.env`), update and removal:
[`deploy/kairos-bundle/README.md`](deploy/kairos-bundle/README.md).

**Verified on the test VM** (2026-12-10, Kairos v0.4.10, kairos-agent v2.26.0, x86_64), with the bundle built from
this branch and installed offline (`--local-file run:///…tar`):

- `install-bundle` wrote `/usr/local/bin/sysmon-mcp` (0755) and `/usr/local/cloud-config/90_sysmon-mcp.yaml` (0644,
  identical to the repo file). The existing `cloud-config` directory kept its mode (0770, group `admin`) and its other
  files.
- After a reboot the boot stage wrote the unit (byte-identical to the embedded text), enabled and started it:
  `active`, `Type=notify`, `NRestarts=0`. `--check` returned `ok`, and `tests/integration.sh` against the installed
  binary passed 54, failed 0.
- With `SYSMON_TOKEN` in `/usr/local/etc/sysmon-mcp.env` (root:root 0600) and a restart: 401 without a token and with
  a wrong one, 200 with the right one. The same after a second reboot.
- `kairos-agent run-stage --override-cloud-init-paths <file> boot` still reran every boot step of the system, so the
  bundle only asks for a reboot.

## Client setup

HTTP (the server must be running; add `--header "Authorization: Bearer <token>"` if `SYSMON_TOKEN` is set):

```bash
claude  mcp add --transport http sysmon http://127.0.0.1:8765/mcp
copilot mcp add --transport http sysmon http://127.0.0.1:8765/mcp
# with a token (repeat --header for more headers):
claude  mcp add --transport http sysmon http://127.0.0.1:8765/mcp --header "Authorization: Bearer <token>"
copilot mcp add --transport http --header "Authorization: Bearer <token>" sysmon http://127.0.0.1:8765/mcp
```

Codex CLI: `codex mcp add sysmon --url http://127.0.0.1:8765/mcp`.

The syntax matches `claude mcp add --help` (Claude Code 2.1.335), `copilot mcp add --help` (Copilot CLI 1.0.124) and
`codex mcp add --help` (Codex CLI 0.174.0); the Copilot form was also run. Copilot stores the server in `~/.copilot/mcp-config.json`. None of the three
has an option for a Unix socket.

stdio (the client starts its own copy of the binary, so no service is needed, and `peaks` only covers that session):

```bash
claude mcp add sysmon -- /opt/sysmon/sysmon-mcp
claude mcp add sysmon -- docker run -i --rm sysmon-mcp
```

If a client cannot reach a Unix socket, bridge it to loopback TCP:

```bash
socat TCP-LISTEN:8765,bind=127.0.0.1,fork,reuseaddr UNIX-CONNECT:/run/sysmon/sysmon.sock
```

The bridge makes the socket reachable from a browser, and the server does not check `Host` on a Unix socket by default.
Set `SYSMON_ALLOWED_HOSTS=localhost` on the service to turn the check on (see [Security](#security)), or use a token.

(Tested on the VM with socat 1.8.1.3, run as the agent user, with Claude Code connected through it.) Test the
socket directly with `curl --unix-socket /run/sysmon/sysmon.sock http://localhost/mcp ...`.

### Observed client behavior

Measured on the test VM on 2026-12-10 (HTTP, from the server's request log):

| Client | MCP era | Opens push stream | Unix socket |
|---|---|---|---|
| Claude Code 2.1.335 | modern `2026-07-28` (`client=claude-code/2.1.335` in `_meta`) | **no**, neither `subscriptions/listen` nor a legacy `GET`, in `-p` or interactive mode, although discover advertises `resources.subscribe` | no; works through the socat bridge |
| Copilot CLI 1.0.124 | modern `2026-07-28` (`client=copilot-cli/1.0.124` in `_meta`) | **no**, in `-p` or interactive mode | no option for it |
| Codex CLI 0.174.0 | **legacy `2025-06-18`** (`initialize`, `clientInfo` `codex-mcp-client/0.174.0`) | **no** legacy `GET`, in `exec` or interactive mode | no option for it |

Claude Code calls `server/discover`, `tools/list` and `resources/list` at start, then `tools/call` for tools and
`resources/read` for an `@sysmon:sysmon://health` mention. Copilot CLI calls `server/discover` and `tools/list` at
start, then `tools/call`; it does not list resources. Codex CLI sends `initialize` (version `2025-06-18`),
`notifications/initialized`, `tools/list` and `tools/call`, all in the legacy era, which makes it the live test of the
legacy path. Because none of the three clients subscribes, push alone reaches no agent. The
[client hooks](#client-hooks---hook) are therefore the main delivery channel, with the agent guidance below as the
fallback.

#### Client hooks, measured live

Test VM: 2 vCPU, 8 GB RAM, 4 GB swap, earlyoom v1.7 (SIGTERM at 5 % free RAM and 10 % free swap), Kairos bundle install
with `SYSMON_HOOKS=1` and the token file. Clients: Claude Code 2.1.335 and Copilot CLI 1.0.124/1.0.125 (upgraded during
the tests). Runs on 2026-12-11 (v0.3.0, v0.3.1) and 2026-12-12 (v0.3.2, v0.3.3).

Payloads and decisions (v0.3.0):

- Claude Code's PreToolUse and PostToolUse payloads match what `--hook claude` parses: `tool_name` `Bash`,
  `tool_input.command`. The PostToolUse `tool_response` has `stdout`, `stderr` and `interrupted` and no exit code, so the
  kill explainer is based on the earlyoom journal, not on exit codes.
- Copilot CLI's payload was not captured directly: a project-level `.github/hooks` file is skipped in a folder that is
  not trusted, and the trust setting was left alone. The installed policy hook (`/etc/github-copilot/policy.d/`) did deny
  a live `copilot -p` shell call under a forced critical status, which shows that its shell-tool payload is parsed
  correctly.
- Forced states used a private server (`SYSMON_LISTEN` pointing the hooks at it, `SYSMON_THRESHOLDS` forcing the status).
  At `critical`, live Claude Code (`claude -p`) and Copilot CLI (`copilot -p`) both refused `docker run ...` and quoted the
  sysmon reason. At `warn`, Claude Code received the context in PreToolUse and Copilot CLI in postToolUse (its
  preToolUse cannot add context).
- Without the token the hook gets 401 and fails open (empty output, exit 0). A manual hook run takes 8-24 ms when idle.
  The repeat throttle works.

Real memory pressure: `tests/pressure.sh --containers 9 --mb 900 --duration 100`, with a loop running the Claude and
Copilot pre and post hooks about every 4 s, plus a live `claude -p` asked to run `docker run` during `critical`. Results
per release:

| | v0.3.0 | v0.3.1 | v0.3.2 | v0.3.3 |
|---|---|---|---|---|
| Pre-hook worst latency | timed out in 3 of about 30 critical samples (300 ms budget) | 1.6 s | 4.1 s | 0.44 s |
| Post-hook worst latency | earlyoom lookup timed out (300 ms budget) | 3.5 s | 5.6 s | 1.6 s |
| Post hooks that failed open (timeout) | not recorded | 26 | 17 | 0 |
| Kill explainer shown | no | never | only after the pressure eased | within 0-5 s of each kill, once per kill and client |
| sysmon restarts | 0 | 1 | 0 | 0 |

What changed between the releases:

- v0.3.1 (#35): hook timeout 1000 ms; the earlyoom lookup has its own 2000 ms budget and runs only when health is not `ok`.
- v0.3.2 (#37): single-flight and cached journal read; `MemoryMax` 64M to 128M.
- v0.3.3 (#39): one long-lived `journalctl -f` follower. The per-call `journalctl -n 50` walked the whole system journal
  (2.8-3.8 s even on an idle machine), and the journal page cache filled the service cgroup (about 125 MB file against
  about 5 MB anon). The follower answers from memory: the `earlyoom` tool answered in 88 ms with `journal: "following"`.

v0.3.3 run: at `critical`, both clients refused all 16 `docker run` hook calls, and the live `claude -p` refused and quoted
the reason verbatim. No hook failed open. The first kill was reported in the next post hook, in the second it happened.
`pressure.sh` listed all 10 kills from the `earlyoom` tool. Service memory after the run was 15 MB (7 MB anon, 6 MB
file). The 128 MB peak came from the follower's first journal read at service start, before the load, and is reclaimable
page cache. `MemoryMax` stays 128M.

For operators: under this load earlyoom also killed agent processes (claude, copilot, codex) besides the memory hogs, and
the agents' own user services restarted them. sysmon cannot prevent that; earlyoom's avoid and prefer lists can.

Copilot can be tried without touching its configuration:
`copilot --additional-mcp-config @mcp.json --allow-tool sysmon`, with
`{"mcpServers":{"sysmon":{"type":"http","url":"http://127.0.0.1:8765/mcp","tools":["*"]}}}` in `mcp.json`. Codex the
same way: `codex exec -c 'mcp_servers.sysmon.url="http://127.0.0.1:8765/mcp"' "..."` (also works for the interactive
`codex`).

To measure a client (again), run this on the VM, once per client:

1. Start the server with request logging: set `SYSMON_LOG_LEVEL=info` (the default; make it explicit with a drop-in
   `Environment=SYSMON_LOG_LEVEL=info`), then `sudo systemctl restart sysmon-mcp`.
2. Note the time, then add the client (see above) and start it in a new session.
3. Ask it to call the `sysmon` `health` tool.
4. Read the log:

   ```bash
   journalctl -u sysmon-mcp --since '10 min ago' -o cat | grep -E 'msg=(request|"subscription (opened|closed)"|push)'
   ```

   - **Era and protocol version:** `era=modern|legacy` and `version=` on the `msg=request` lines. Also
     `mcp_protocol_version=` (the header).
   - **Modern client:** `rpc_method=server/discover` or `tools/call` with `client=<name>/<version>` on the same line.
   - **Legacy client:** `rpc_method=initialize` with `client=<name>/<version>` and `version=2025-...`. Later lines
     carry no `client`.
   - **Push stream:** a legacy `GET` shows as `http_method=GET era=legacy status=200` plus
     `msg="subscription opened" kind=legacy_stream`. A modern one shows `rpc_method=subscriptions/listen` and
     `kind=modern_listen`. If neither appears, the client does not open a push stream. Count them with
     `... | grep -c 'subscription opened'`.
   - **Close reason:** `msg="subscription closed" ... reason=client_closed|overflow|...`.
5. **Unix socket reachability:** switch to the Unix socket variant (or run the socat bridge), configure the client with
   the socket URL (or the bridge's loopback URL), and repeat steps 2 to 4. Lines with `transport=unix` show a direct
   connection. If the client cannot connect, it cannot use a Unix socket directly. Also test as the agent user:
   `curl --unix-socket /run/sysmon/sysmon.sock http://localhost/mcp` must not return a permission error.
6. Write the values into the table.

## Testing from the command line

A running service can be called with `curl` and `jq`, without an MCP client. The modern era (`2026-07-28`) is stateless,
so every call is one `curl`. It needs the headers `MCP-Protocol-Version`, `Mcp-Method` and, for `tools/call`, `Mcp-Name`,
and the `_meta` fragment in `params`.

```bash
URL=http://127.0.0.1:8765/mcp
MV=2026-07-28
META='"_meta":{"io.modelcontextprotocol/protocolVersion":"'$MV'","io.modelcontextprotocol/clientCapabilities":{}}'
# only if the service has a SYSMON_TOKEN: the hook token file holds the same token (see "Installing the hooks")
TOKEN=$(cat /usr/local/etc/sysmon-mcp-hook.token)   # or: TOKEN=$(sudo cat ...)
```

Never echo the token or paste it into a shared log; reading it from the file keeps it out of the shell history.
A small helper, `mcp <tool> [arguments-json]`, prints the tool result:

```bash
mcp() {
  local tool=$1 args=${2:-'{}'}
  curl -sS "$URL" \
    -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
    -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: tools/call' -H "Mcp-Name: $tool" \
    -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"'"$tool"'","arguments":'"$args"','"$META"'}}' \
    | jq '.result.structuredContent // .error // .result'
}
```

```bash
curl -sS "$URL" -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: tools/list' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{'"$META"'}}' | jq -r '.result.tools[].name'
mcp health | jq '{status, reasons, notes, server_rss_mib, last_kill_at}'
mcp top_memory_processes '{"n":5}'
mcp containers '{"limit":50}' | jq '.containers[] | select(.oom_kills > 0)'
mcp earlyoom | jq '{journal, kernel_journal, kills: [.kills[] | {at, killer, name, constraint, memory_max_mib}]}'
mcp peaks '{"window_s":3600}' | jq '{worst_status, max_ram_drop_pp, max_server_rss_mib, kernel_oom_kills}'
mcp events '{"kind":"kill","limit":20}' | jq '{persistent, kills: [.events[].kill.name]}'
/usr/local/bin/sysmon-mcp --version
```

The full guide covers the examples for all eleven tools, a check of a container memory-limit (memcg) kill by the
kernel OOM killer, a manual `--hook` run and the common errors (401, `-32020` header mismatch, connection refused):
[`docs/curl-testing.md`](docs/curl-testing.md), or as one web page,
[`docs/curl-testing.html`](docs/curl-testing.html) (download it and open it in a browser; it has no external
resources and follows the light or dark setting).

## Agent guidance

Add this to `AGENTS.md` / `CLAUDE.md` on agent VMs:

> Before starting heavy parallel work (many containers, parallel builds/tests), call `sysmon.health`. If the status is `warn`, reduce parallelism; if `critical`, stop starting new work and wait until it is `ok`.

The tool is named `health` on the server `sysmon`. The server sends the same advice in its `instructions` field.
None of Claude Code, Copilot CLI and Codex CLI opens a push stream (see Observed client behavior), so the primary channel
is the [client hooks](#client-hooks---hook) on Claude Code and Copilot CLI, which put the status into the agent's context
(and deny heavy commands at `critical`) without the agent asking. Keep this guidance anyway: it covers clients without
hooks (Codex CLI), machines where the hooks are not installed, and the moments between two hook runs.

## Security

- **Read-only:** there are no write or mutating tools, and the service needs no privileges.
- **Check order** for HTTP requests: path other than `/mcp` is `404`, then any `Origin` header or a `Host`
  header that is not allowed is `403` (DNS-rebinding protection, see below), then a missing or wrong token is `401`, then the
  method (`POST` and `GET` only, else `405`). Protocol errors in the request itself (400, 408, 411, 413, 431) are
  answered before that. `POST` with a `Content-Type` other than `application/json` is `415`, and `GET` without
  `Accept: text/event-stream` is `406`.
- **DNS rebinding:** a web page can point its own name at `127.0.0.1` and so reach a local server from the browser. CLI
  clients do not send `Origin`, so any request with one is refused. Browsers may omit it, but then `Host` still names the
  foreign site. On TCP the server accepts only `localhost`, `127.0.0.1`, `[::1]`, the address it is bound to (unless that is
  the wildcard `0.0.0.0` or `[::]`) and the entries of `SYSMON_ALLOWED_HOSTS`, with any port; a missing `Host` is refused
  too. On a Unix socket `Host` is checked only when `SYSMON_ALLOWED_HOSTS` is set.
- **Token:** the SHA-256 of the presented `Authorization` header value is compared with the SHA-256 of
  `Bearer <token>` using `CryptographicOperations.FixedTimeEquals`, so neither timing nor length leaks. The token is
  never written to a log. It is optional: with no token, any local process that can connect is served.
- **Limits:**

  | Limit | Value |
  |---|---|
  | Request body | 1,000,000 bytes (413 above; chunked bodies get 411) |
  | Request headers | 16 KiB (431 above) |
  | Header deadline | 10 s for the whole header block (408), so trickling bytes does not hold a connection |
  | Body deadline / write timeout | 10 s / 5 s |
  | Concurrent connections | 64; more get an immediate 503 |
  | Request body bytes held at once | 8 MiB across all connections, in buffers rented from a private pool; a request that does not fit gets 503 with `Retry-After: 1` |
  | Push subscribers | 32, each with a queue of 16 messages (overflow drops the subscriber) |
  | Stdio line | 1 MiB; a longer line is skipped with an error response |
  | SSE keepalive | every 15 s |
  | Graceful shutdown | streams get up to 2 s to finish |

- **Unix socket:** at start, an existing path is removed only if it is a socket **and** nobody answers on it. A regular
  file, or a socket in use, makes the server refuse to start (exit 1). The mode is set before `listen()`, and the socket
  is removed on shutdown. Put it in a 0750 directory (`RuntimeDirectory`).
- **Loopback by default:** the default address is `tcp://127.0.0.1:8765`. Non-loopback binds must be chosen explicitly.
- **No sessions:** the server never creates an `Mcp-Session-Id`. Legacy state exists only for a stdio process.
- The server reads only the variables listed above and never enumerates the environment.
- **Event history:** `events.jsonl` (always created 0600, whatever the umask, and tightened to 0600 if found wider; in the 0700 state directory) holds status changes, kill identities and host snapshots (names, uids, ids and numbers), never command lines or environments. It is the only file the service writes.
- **No command lines or environments:** the server never reads `/proc/<pid>/cmdline` or `/proc/<pid>/environ`. A process is identified by `comm`, `status` (`Name`, `PPid`, `Uid`, `VmRSS`) and `cgroup` only (see [Identifying killed processes](#identifying-killed-processes)).
- **Client hooks:** `--hook` is read-only like the service. It runs as the agent user, so it has that user's rights and
  nothing more; it only talks to the service and writes a small state file under `$XDG_RUNTIME_DIR/sysmon-hook/` (0700).
  It can only add context text or deny a tool call (a heavy shell command at `critical`); it cannot run or change
  anything. The managed-settings and policy locations are root-owned, so the agent cannot disable the hooks. It always
  exits 0 and fails open. The token reaches it through `SYSMON_TOKEN_FILE`, never through the world-readable config.
- **The `docker` group is root-equivalent.** "The agent cannot stop or change the service" holds only if the agent user
  is not in the `docker` group. On VMs where agents run containers it is, so the service then guards against mistakes,
  not against a hostile agent (the same holds for the hooks: such an agent can also stop them from asking).

## Tests

| Command | Covers |
|---|---|
| `dotnet test` | 1391 unit tests (xUnit): `/proc`, `/proc/diskstats` and cgroup fixture parsers, thresholds, hysteresis, health assessment, peaks ring, header validation (including the base64 sentinel), era selection, MCP dispatch and tools, HTTP reader and server, stdio transport, push hub, event store and recorder, configuration, listen addresses, logging, sd_notify, client hooks |
| `bash tests/integration.sh [binary]` | 78 checks against the published AOT binary (default path under `src/SysMon/bin/Release/net10.0/linux-x64/publish/`): `SYSMON_WATCH_CGROUPS` (`watched` empty by default, the cgroup2 root present), TCP, Unix socket and TCP with token (both eras, error codes, Origin, token, push streams, keepalive), stdio (modern and legacy), sd_notify (`READY=1`, `STOPPING=1`), `--hook` (deny, context, fail open), the GC budget (a 20 s `top_memory_processes` loop keeps VmHWM under 40 MiB, with and without an emulated 128 MiB gen0 budget; `health` and `peaks` report the server RSS). Needs `bash`, `curl`, `jq`; the sd_notify part needs `socat` and is skipped without it |
| `bash tests/pressure.sh [--containers N] [--mb MIB] [--duration S] [--yes] [--dry-run] [--help]` | **Manual, on the target VM only.** Starts memory hogs in Docker containers until earlyoom acts, records both push streams and a per-second `health` sample, then prints a timeline: first `warn`/`critical` push, earlyoom kills, minimum RAM %, and whether sysmon-mcp survived. Reads `SYSMON_URL` and `SYSMON_TOKEN`. Use `--dry-run` first. Each hog holds base64 of `/dev/urandom` (zram cannot compress it away). If the user cannot read the system journal, the kill lines come from the `earlyoom` tool. Results from the test VM: see Deployment |

## Project layout

```
src/SysMon/
  Program.cs, CheckCommand.cs   CLI entry point and the --check one-shot
  Hosting/                      configuration, logfmt logger, listen addresses, sd_notify, service graph
  Hooks/                        --hook: client hook input, decision, output, state file, tiny HTTP client
  Metrics/                      /proc and /sys readers and parsers, earlyoom via systemctl/journalctl
  Events/                       event history: records, JSON Lines store, recorder
  Monitor/                      thresholds, assessment, hysteresis, monitor loop, peaks ring buffer
  Protocol/                     JSON-RPC, era selection, MCP dispatcher, tools, payloads
  Push/                         subscriber hub (bounded queues)
  Transports/                   stdio and the hand-written HTTP server
tests/
  SysMon.Tests/                 unit tests with fixture files
  integration.sh, pressure.sh   integration test and manual pressure test
deploy/
  systemd/sysmon-mcp.service    hardened unit (TCP active, Unix socket variant commented)
  sysusers.d/sysmon.conf        static user for the Unix socket variant
docs/poc/                       the original proof of concept
Dockerfile                      chiseled Ubuntu 24.04 image
```

## Spec deviations

Deviations from [`sysmon-mcp-agent-prompt.md`](sysmon-mcp-agent-prompt.md) and from the MCP specification, or points the
specification leaves open:

- **`resources.subscribe` instead of a `subscriptions` capability.** The `2026-07-28` `ServerCapabilities` has no
  `subscriptions` key, so modern `server/discover` advertises `resources: {subscribe: true}`. The legacy `initialize`
  result keeps `resources: {}`, because legacy `resources/subscribe` is not implemented.
- **Notifications are accepted without modern headers.** A notification POST (any era) is never validated and gets `202`.
- **`Last-Event-ID` is ignored.** A reconnecting legacy `GET` stream starts with the current status. There is no replay.
- **Legacy push over stdio.** After `initialize` on stdio, `notifications/message` lines are pushed on stdout without
  a separate stream (stdio has no `GET`). Legacy sessions exist only there.
- **`status` is the worse of two values** (fresh sample and monitor state), see Health assessment.
- **A request with neither era marker is legacy `2025-03-26`**, and `initialize` with no version header is not special.
- **`logging/setLevel` and `ping`** are accepted in the legacy era and do nothing.
- **List-changed flags in `subscriptions/listen` are never honored** (the tool and resource lists are static).
- **Stretch goal not implemented:** pushing on an earlyoom kill (the journal is followed only to serve the `earlyoom` tool; see Features).
- **No `-aot` runtime-deps tag:** the Dockerfile uses `10.0-noble-chiseled` because `10.0-noble-chiseled-aot` does not exist.
- **Version string:** `--version` includes `+<commit>` in a git checkout.
- Verified on a test VM and with Claude Code, Copilot CLI and Codex CLI: see Deployment and Observed client behavior.

## License

[MIT](LICENSE).
