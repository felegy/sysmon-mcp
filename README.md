# sysmon-mcp

A small, read-only **MCP server** that reports Linux system health (memory, swap, PSI, zram, load,
earlyoom) to AI coding agents such as **Claude Code** and **GitHub Copilot CLI**. It can also push a warning
when memory pressure rises. Agents can then reduce parallel work (Docker containers, builds, test suites)
**before** earlyoom kills it.

It is a single **.NET 10 Native AOT** binary with no runtime dependencies. It runs as a hardened
**systemd system service**, so the unprivileged agent user cannot stop it or tamper with it.

> **Status: work in progress.** This README describes the target design (see
> [`sysmon-mcp-agent-prompt.md`](sysmon-mcp-agent-prompt.md)). `Program.cs` is a **proof of concept**
> (v1.4), not the implementation. It is a single file that speaks legacy MCP only and has no tests. It stays
> in the repo as a reference for the `/proc`/`/sys` readers and the raw-socket HTTP layer.
> Target layout: `src/SysMon/{Metrics,Protocol,Transports,Monitor}/`, `tests/`.

## Background

The target is an agent VM (Ubuntu, 8 GB RAM) with **zram** swap (~3.9 GiB) and **earlyoom**. earlyoom kills
the largest process when available RAM is below 5% **and** free swap is below 10%. Agents often start many
containers in parallel and cannot see the machine's memory state, so earlyoom kills their work without
warning (exit 137, `OOMKilled=false`). sysmon-mcp gives agents that view and warns them before the kill.

## Features

- **Dual-era MCP**
  - Modern: protocol revision `2026-07-28`. Stateless, no `initialize`, per-request `_meta`,
    `server/discover`, `subscriptions/listen`.
  - Legacy: `2025-03-26` … `2025-11-25`. `initialize` handshake, standalone `GET` SSE stream,
    `notifications/message`.
  - The era is chosen per request: modern `_meta` or an `MCP-Protocol-Version: 2026-07-28` header selects
    modern; `initialize` selects legacy; a request with neither is treated as `2025-03-26`.
- **Transports:** stdio, HTTP over TCP, HTTP over a Unix domain socket (endpoint `/mcp`).
- **Tools** (all read-only, `readOnlyHint`). Results are JSON in `text` content, plus `structuredContent`:

  | Tool | Args | Returns |
  |---|---|---|
  | `health` | – | `status` (`ok`/`warn`/`critical`), `reasons`, memory summary, memory PSI. *Call first.* |
  | `memory` | – | RAM / swap in MiB and % |
  | `pressure` | – | PSI for cpu / memory / io (`some`/`full`, avg10/60/300, total) |
  | `zram` | – | Per-device stored, compressed and RAM-used sizes, compression ratio |
  | `load` | – | Load averages, CPU count |
  | `top_memory_processes` | `n` (1–50, default 10) | pid, name, rss_mib, cgroup / container ID |
  | `earlyoom` | – | service state, kernel `oom_kill` counter, recent journal lines |
  | `peaks` | `window_s` (default 300) | Worst values and status transitions in the window (ring buffer) |

- **Resource:** `sysmon://health` (`application/json`), the same payload as the `health` tool.
- **Push**
  - Modern: `subscriptions/listen` on `sysmon://health` sends `notifications/resources/updated` on every
    status change. Over HTTP it is an SSE stream with a keepalive every 15 s. On SIGTERM the subscription
    ends gracefully.
  - Legacy: `GET /mcp` (`Accept: text/event-stream`) sends the current status first, then
    `notifications/message` (`logger: "sysmon"`) on every change.
- **Monitor loop:** one background thread samples every `SYSMON_INTERVAL_MS`. It escalates at once and
  de-escalates only after 5 consecutive calmer samples (hysteresis). It feeds the `peaks` buffer. Each
  subscriber has a bounded queue, so a slow subscriber is dropped and never blocks the loop.
- **Stretch goal:** follow the earlyoom journal, push at once on a real kill, and record the victim in `peaks`.

## Health assessment

| Condition | Status |
|---|---|
| RAM available < 10% | `critical` |
| RAM available < 20% | `warn` |
| Swap free < 15% (if swap exists) | `warn` |
| Memory PSI `full avg10` > 10 | `critical` |
| Memory PSI `some avg10` > 20 | `warn` |

These thresholds fire **before** earlyoom (~5% RAM and ~10% swap). For a status other than `ok`, the
reasons include the advice to reduce parallel containers/jobs. Override them with `SYSMON_THRESHOLDS`.

Data sources: `/proc/meminfo`, `/proc/pressure/*`, `/sys/block/zram*/{mm_stat,disksize}`, `/proc/loadavg`,
`/proc/<pid>/{status,cgroup}`, `/proc/vmstat`, `systemctl is-active earlyoom`, `journalctl -u earlyoom`.
A missing or unreadable source is not an error. No root is needed.

## Usage

```
sysmon-mcp                 # stdio transport (the agent spawns it)
sysmon-mcp --http [addr]   # HTTP transport; addr overrides SYSMON_LISTEN
sysmon-mcp --check         # print one health JSON and exit; non-zero exit code on critical
sysmon-mcp --version
```

## Configuration

| Variable | Default | Meaning |
|---|---|---|
| `SYSMON_LISTEN` | unset → stdio | `tcp://127.0.0.1:8765`, `tcp://[::1]:8765`, `unix:///run/sysmon/sysmon.sock` or a bare absolute path. Setting it enables HTTP mode. |
| `SYSMON_SOCKET_MODE` | `660` | Octal mode of the Unix socket file |
| `SYSMON_TOKEN` | unset | Optional bearer token; required on every HTTP request when set |
| `SYSMON_INTERVAL_MS` | `1000` | Sampling interval, clamped to 200–60000 |
| `SYSMON_LOG_LEVEL` | `info` | `debug` / `info` / `warn` / `error`. Logs go to stderr only. |
| `SYSMON_THRESHOLDS` | built-in | e.g. `ram_warn=20,ram_crit=10,swap_warn=15,psi_some_warn=20,psi_full_crit=10` |

At `info` level every request is logged with the transport, HTTP method, protocol version, JSON-RPC method,
client info, chosen era, status and duration. Subscription opens and closes, and every push, are logged too.

## Build

Requirements: .NET 10 SDK, `clang`, `zlib1g-dev`.

```bash
dotnet publish -c Release -r linux-x64     # also linux-arm64
```

The result is a single stripped, size-optimized AOT binary. The build must have zero AOT/trimming warnings,
so JSON uses `Utf8JsonWriter`/`JsonDocument` only and nothing is reflection-based.

## Deployment (systemd)

Install the binary to `/opt/sysmon/sysmon-mcp` and add `sysmon-mcp.service`:

- **TCP (default):** `SYSMON_LISTEN=tcp://127.0.0.1:8765`, `DynamicUser=yes`,
  `SupplementaryGroups=systemd-journal`.
- **Unix socket:** a static `sysmon` user (`sysusers.d`: `u sysmon - -`), `Group=<agent group>`,
  `RuntimeDirectory=sysmon`, `RuntimeDirectoryMode=0750`. The 0750 directory closes the short window
  between `bind` and `chmod` on the socket.
- **Hardening:** `NoNewPrivileges`, empty `CapabilityBoundingSet`, `ProtectSystem=strict`, `ProtectHome`,
  `PrivateTmp`, `PrivateDevices`, `ProtectKernelModules`, `ProtectControlGroups`,
  `RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX`, `OOMScoreAdjust=-500`, `MemoryMax=64M`,
  `Restart=on-failure`.
- **Do not** use `ProcSubset=pid` or `ProtectProc=invisible`: they hide `/proc/meminfo`, `/proc/pressure`
  and other users' processes. **Do not** add the `docker` group: it is root-equivalent.

For VM images: a multi-stage Dockerfile (`mcr.microsoft.com/dotnet/sdk:10.0` + clang + zlib1g-dev) builds the
binary, and only the binary is copied into the image.

## Client setup

```bash
claude  mcp add --transport http sysmon http://127.0.0.1:8765/mcp
copilot mcp add --transport http sysmon http://127.0.0.1:8765/mcp
# with a token: --header "Authorization: Bearer <token>"
```

If a client cannot reach a Unix socket, bridge it to loopback TCP:

```bash
socat TCP-LISTEN:8765,bind=127.0.0.1,fork,reuseaddr UNIX-CONNECT:/run/sysmon/sysmon.sock
```

### Observed client behavior

| Client | MCP era | Opens push stream | Unix socket |
|---|---|---|---|
| Claude Code | TBD | TBD | TBD |
| Copilot CLI | TBD | TBD | TBD |

These values will come from the request log (see Configuration).

## Agent guidance

Add this to `AGENTS.md` / `CLAUDE.md` on agent VMs:

> Before starting heavy parallel work (many containers, parallel builds/tests), call `sysmon.health`.
> If the status is `warn`, reduce parallelism; if `critical`, stop starting new work and wait until it is `ok`.

## Security

- Read-only: there are no write or mutating tools.
- Requests with an `Origin` header get `403` (DNS-rebinding protection). CLI clients do not send `Origin`.
- The optional bearer token is compared in constant time. A missing or wrong token gets `401`.
- Limits: request body 1 MB, headers 16 KiB, no chunked request bodies, timeouts on all socket I/O,
  bounded buffers and queues.
- The TCP listener binds to loopback only by default.

## Tests

- Unit tests (xUnit): parsers with `/proc` fixture files, thresholds, hysteresis, header validation
  (including the base64 sentinel), era selection.
- `tests/integration.sh` (bash + curl + jq): runs against the AOT binary over TCP and the Unix socket,
  covering both eras, error codes, push streams and stdio.
- `tests/pressure.sh`: a manual test on the VM. It measures when `warn`/`critical` pushes arrive compared
  with the earlyoom kill.
