# Deployment

The container image, the systemd service and Kairos. Overview: [README](../README.md#install).

## Requirements

**C library.** The binary needs glibc 2.34 or newer on the host, also for the hooks and the Kairos bundle. Only the container image brings
its own. Tried with the x64 binary of 0.11.7:

| System | glibc | Result |
|---|---|---|
| Ubuntu 22.04, Debian 12, Rocky Linux 9, Amazon Linux 2023 | 2.34 to 2.36 | works |
| Ubuntu 20.04, Debian 11, Rocky Linux 8 | 2.28 to 2.31 | does not start: ``version `GLIBC_2.34' not found`` |
| Alpine | none (musl) | does not start: `not found` |

CI compares both binaries with the version in the README (`tests/glibc.sh`).

**Kernel and system.** Nothing here stops the service from starting:

| Missing | Effect |
|---|---|
| PSI (`/proc/pressure`, Linux 4.20 or newer) | `health` cannot check memory, IO and CPU pressure. RAM, swap and disks are still checked. RHEL 8 and newer have it [off by default](https://docs.redhat.com/en/documentation/red_hat_lightspeed/1-latest/html-single/assessing_and_monitoring_rhel_resource_optimization_with_red_hat_lightspeed/index); the kernel parameter `psi=1` switches it on |
| cgroup v2 | `containers` is empty, and a cgroup in `SYSMON_WATCH_CGROUPS` counts as not present |
| systemd and its journal | No unit: start `sysmon-mcp --http` another way. `earlyoom` reports `active: "unknown"` unless it finds the process, and nobody learns who was killed; only the number of kernel kills is known |

## Container image

```bash
docker build -t sysmon-mcp .
```

Or pull the multi-arch (amd64, arm64) image from GitHub Container Registry:
`docker pull ghcr.io/felegy/sysmon-mcp:<tag>`. Tags: `edge` and `sha-<short>` follow `main`; a release `vX.Y.Z` gets
`X.Y.Z`, `X.Y` and `latest`.

The Kairos bundle (the binary and a yip file, see [Kairos](#kairos-immutable-os)) is a separate multi-arch package,
`ghcr.io/felegy/sysmon-mcp-bundle:<tag>`, with the same tags.

Two stages: `mcr.microsoft.com/dotnet/sdk:<version>-noble-aot` (clang and zlib preinstalled) builds the binary, and
`mcr.microsoft.com/dotnet/runtime-deps:<version>-noble-chiseled` (Ubuntu 24.04, no shell, no package manager) runs it. There is
no `-aot` runtime-deps tag for .NET 10, so the plain chiseled tag is the base. Both are pinned by version and digest
([why](development.md#sdk-version)); Dependabot proposes
the updates. It runs as the non-root `app` user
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
- `containers` returns an empty list even when containers run on the host, because the container has its own cgroup namespace.
- `disk` does not see the host's filesystems, only what is mounted into the container (such as `/etc/hosts`).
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

Files: [`deploy/systemd/sysmon-mcp.service`](../deploy/systemd/sysmon-mcp.service) and
[`deploy/sysusers.d/sysmon.conf`](../deploy/sysusers.d/sysmon.conf).

Install:

```bash
sudo install -m 0755 -o root -g root sysmon-mcp /usr/local/bin/sysmon-mcp
sed 's#/opt/sysmon/sysmon-mcp#/usr/local/bin/sysmon-mcp#' deploy/systemd/sysmon-mcp.service \
  | sudo tee /etc/systemd/system/sysmon-mcp.service >/dev/null
sudo systemctl daemon-reload
sudo systemctl enable --now sysmon-mcp
```

Optional, for Claude Code and Copilot CLI on this machine (see [Installing the hooks](hooks.md#installing-the-hooks), including the
token file):

```bash
sudo install -D -m 0644 -o root -g root deploy/hooks/claude-managed-settings.json /etc/claude-code/managed-settings.d/50-sysmon-mcp.json
sudo install -D -m 0644 -o root -g root deploy/hooks/copilot-policy.json /etc/github-copilot/policy.d/sysmon-mcp.json
```

The hook configs expect the binary at `/usr/local/bin/sysmon-mcp`. The unit file in the repo has
`/opt/sysmon/sysmon-mcp`, so the `sed` above changes that path.

If you installed to `/opt/sysmon` before, the old binary stays there. Change stdio client entries that point to
`/opt/sysmon/sysmon-mcp`, then remove the directory.

Verify:

```bash
systemctl status sysmon-mcp
journalctl -u sysmon-mcp -n 20 -o cat
curl -s -H 'Content-Type: application/json' -H 'MCP-Protocol-Version: 2026-07-28' -H 'Mcp-Method: server/discover' \
  -d '{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}' \
  http://127.0.0.1:8765/mcp
/usr/local/bin/sysmon-mcp --check
```

**State.** `StateDirectory=sysmon-mcp` (mode 0700) gives the service a writable directory for the [event history](tools.md#event-history),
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

**Hardening.** The spec lines: `NoNewPrivileges`, empty `CapabilityBoundingSet`, `ProtectSystem=strict`, `ProtectHome=read-only`,
`PrivateTmp`, `PrivateDevices`, `ProtectKernelModules`, `ProtectControlGroups`,
`RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX`, plus `OOMScoreAdjust=-500`, `MemoryMax=128M`,
`Restart=on-failure`. `ProtectHome` is `read-only` and not `yes`, because `yes` hides `/home`: if it is a filesystem of its own,
the service could not see that it is full. The service reads no files there, but with `read-only` it could read those that are open to
every user. If you prefer `yes`, set it in a drop-in; `health` then names the hidden filesystem in `notes`. Extra lines, none of which touch `/proc`, `/sys`, the journal or `systemctl`:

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

`MemoryMax` test: 64 parallel clients, each posting a 1 MB body in a loop for 30 s, as the agent user. This was the
worst load a local client can create within the per-request limits while the server took 64 connections (64 x 1 MB).
The table shows how the limits grew; the last part is about the systemd unit, where the .NET runtime behaves differently.

| Server version and setting | Result |
|---|---|
| no body budget, `MemoryMax=64M` (the unit) | all 4813 requests answered; `MemoryPeak` 67.8 MB, `memory.events max` 3122, no OOM kill; 38.2 MB swap peak: at the cap the kernel swaps the service out |
| no body budget, `MemoryMax=16M` | all 4021 requests answered, slower; still swapping, no kill |
| no body budget, `MemoryMax=16M`, `MemorySwapMax=0` | OOM-kill loop: 13 kills and restarts in 30 s, 343 of 6523 requests answered; `Restart=on-failure` brought it back each time within about 2 s |
| 8 MiB body budget, `MemoryMax=64M` | 4781 answered, 104 got 503; peak still about 61 MB (anonymous memory: 1 MB arrays piling up on the large object heap), 10.5 MB swap peak |
| 8 MiB body budget + pooled body buffers, `MemoryMax=64M` | 4769 answered, 86 got 503; peak **19 MB**, cap never reached, no swap; `health` answers in 10 to 40 ms during the load |
| the same, 64 connections that announce 1 MB and never send it | no memory growth (peak 19 MB) |

**The runtime does not see the limit of the unit** (issue #178). In a container with `--memory 128m` the .NET runtime keeps its heap
below 75% of the limit. In the unit it does not: on a Kairos host the service had 17 GB of address space, as without a limit,
instead of 1.2 GB. With requests of 1 MB, the limit up to v0.11.6, garbage then grew until the kernel killed the service: 100
clients that sent a client name of 1 MB were enough on that host, and 16 in a test. So a container test with `--memory` alone says
nothing about the unit. To imitate it, set a heap limit out of reach: `DOTNET_GCHeapHardLimit=40000000` (hex, 1 GiB).

Peaks measured that way, 128 MiB without swap, 4 CPUs, clients that send without a pause for 7 s:

| Request | 1 MB (v0.11.6), 100 clients | 128 KiB, 100 / 500 clients | 64 KiB (current), 100 / 500 clients |
|---|---|---|---|
| client name | OOM kill | 115 / 102 MiB | 60 to 71 / 58 to 77 MiB |
| unknown resource uri, sent back in the error up to v0.11.6 | OOM kill | 76 / 122 MiB | 61 to 72 / 55 to 60 MiB |
| many small JSON values | OOM kill | 35 / 48 MiB | 31 / 44 to 47 MiB |

A baked `System.GC.HeapHardLimit` of 48 or 64 MiB does not replace the smaller requests: with 1 MB they ended in
`OutOfMemoryException`, and many small JSON values could still end the process.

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
sudo kairos-agent install-bundle run://ghcr.io/felegy/sysmon-mcp-bundle:0.12.1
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
`/etc` is rebuilt at every boot, so removing the line and rebooting removes them. The step also writes the settings file of
the hooks, `/etc/sysmon-mcp-hook.env`: the `SYSMON_LISTEN` and `SYSMON_HOOK_*` lines of the env file and, if
`/usr/local/etc/sysmon-mcp-hook.token` exists (you create it: owner root, group the agents' group, mode 0640, the same token as
`SYSMON_TOKEN`), its path as `SYSMON_TOKEN_FILE`. It reads nothing else from the env file.
Details in the bundle README.

Offline install, configuration (`/usr/local/etc/sysmon-mcp.env`), update and removal:
[`deploy/kairos-bundle/README.md`](../deploy/kairos-bundle/README.md).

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
