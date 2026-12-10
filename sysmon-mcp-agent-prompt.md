# Task: build `sysmon-mcp`, a dual-era MCP server for system health (.NET 10, Native AOT)

## 1. Context

I am building a dedicated Linux VM image (Ubuntu, built with a Dockerfile + yip) on which AI coding agents (primarily **Claude Code** and **GitHub Copilot CLI**) run under an **unprivileged, non-sudo user**. The agents often start many Docker containers in parallel (test suites, builds), and the VM can run out of memory.

The VM is already tuned for memory pressure:

- **zram** swap (~3.9 GiB on an 8 GB RAM VM).
- **earlyoom**: kills the largest process when available RAM drops below **5%** *and* free swap drops below **10%**.

In stress tests (10 containers, 8 GB RAM), earlyoom killed 2 containers (exit 137, `OOMKilled=false`), the kernel OOM killer never fired, minimum free RAM was ~300 MiB, free swap briefly reached 0 MiB, and memory PSI peaked at `some` 37% / `full` 31%. The system stayed responsive (`docker ps` < 1.4 s).

**Problem:** the agent cannot see the machine's state well enough to throttle itself before earlyoom kills its work. I want a small, read-only MCP server that gives the agent stable, trustworthy system health data, and that can **push** a warning when memory pressure is rising toward an earlyoom kill.

The server runs as a **systemd system service** (not as the agent user). That way the agent cannot stop or tamper with it, and the service can read the journal (earlyoom logs) without the agent needing extra privileges.

A prototype already exists (`Program.cs` v1.4, hand-written, dependency-free, legacy MCP only). If it is in the repo, use it as a reference for the `/proc`/`/sys` readers and the socket-based HTTP layer, but restructure freely.

## 2. Goal

Implement `sysmon-mcp` as a single **.NET 10 Native AOT** binary that:

1. Speaks **both MCP eras** ("dual-era server"):
   - **Modern**: protocol revision **2026-07-28** (stateless, no `initialize`, per-request `_meta`, `server/discover`, `subscriptions/listen`).
   - **Legacy**: revisions **2025-03-26 … 2025-11-25** (`initialize` handshake, standalone `GET` SSE stream, `notifications/message`).
2. Supports **three transports**: stdio, HTTP over **TCP**, HTTP over a **Unix domain socket**.
3. Exposes read-only **tools**, a **resource** (`sysmon://health`), and **push notifications** when the health status changes.
4. Ships with a hardened **systemd unit**, tests, and a README.

### Read the spec first

Before writing protocol code, read these pages and follow them where they are more precise than this prompt. Where this prompt and the spec disagree, **the spec wins**: tell me what you changed and why.

- Streamable HTTP (modern): https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http
- Subscriptions: https://modelcontextprotocol.io/specification/2026-07-28/basic/patterns/subscriptions
- Versioning and backward compatibility: https://modelcontextprotocol.io/specification/2026-07-28/basic/versioning
- `server/discover`: https://modelcontextprotocol.io/specification/2026-07-28/server/discover
- stdio transport (modern): https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio
- Changelog: https://modelcontextprotocol.io/specification/2026-07-28/changelog
- Schema (error types, `resultType`, `DiscoverResult`): https://modelcontextprotocol.io/specification/2026-07-28/schema
- Legacy Streamable HTTP: https://modelcontextprotocol.io/specification/2025-11-25/basic/transports

I am **not** sure which era Claude Code and Copilot CLI currently speak, or whether they open push streams at all. Do not guess: build the diagnostics in section 9 so I can find out.

## 3. Technical constraints

- **.NET 10**, `PublishAot=true`, `InvariantGlobalization=true`, `OptimizationPreference=Size`, `StripSymbols=true`. Target `linux-x64` (and `linux-arm64` if it is free).
- **Zero AOT/trimming warnings.** No reflection-based JSON serialization: use `Utf8JsonWriter`/`JsonDocument`, or `System.Text.Json` source generators.
- **Dependencies:** prefer no NuGet dependencies (small binary, fast start). The official MCP C# SDK v2 implements 2026-07-28, but pulls in ASP.NET Core/Hosting. **Evaluate it briefly**: if it publishes AOT cleanly, supports both eras, and supports Unix sockets with a reasonable binary size, you may use it. Otherwise hand-roll. Report your decision, the reason, and the resulting binary size.
- Runs **without root**. All data comes from `/proc`, `/sys`, `systemctl is-active`, and (optionally) the journal.
- The server must stay small and survive memory pressure itself: bounded buffers, no unbounded queues, cap request bodies (1 MB) and headers (16 KiB), timeouts on all socket I/O.
- Clean code: file-scoped namespaces, small files by concern (e.g. `Metrics/`, `Protocol/`, `Transports/`, `Monitor/`).

## 4. Configuration (environment variables)

| Variable | Default | Meaning |
|---|---|---|
| `SYSMON_LISTEN` | unset → stdio | `tcp://127.0.0.1:8765`, `tcp://[::1]:8765`, or `unix:///run/sysmon/sysmon.sock` (a bare absolute path also means Unix socket). If set, run in HTTP mode. |
| `SYSMON_SOCKET_MODE` | `660` | Octal permissions of the Unix socket file. |
| `SYSMON_TOKEN` | unset | Optional bearer token. If set, every HTTP request needs `Authorization: Bearer <token>`. Compare in constant time. |
| `SYSMON_INTERVAL_MS` | `1000` | Monitor sampling interval, clamped to 200–60000. |
| `SYSMON_LOG_LEVEL` | `info` | `debug` / `info` / `warn` / `error`. Logs go to **stderr** (journald picks it up). Never write logs to stdout in stdio mode. |
| `SYSMON_THRESHOLDS` | built-in | Optional override, e.g. `ram_warn=20,ram_crit=10,swap_warn=15,psi_some_warn=20,psi_full_crit=10`. |

CLI: `sysmon-mcp` (stdio), `sysmon-mcp --http [addr]` (the `addr` argument overrides `SYSMON_LISTEN`), `sysmon-mcp --version`, `sysmon-mcp --check` (prints one `health` JSON to stdout and exits; non-zero exit code on `critical`, which is useful for scripts).

Unix socket details: delete a stale socket file on start, bind, then set the mode. Document that the socket should live in a `0750` `RuntimeDirectory`, so the brief window before `chmod` is not exploitable.

## 5. Health logic

### Metrics (all read-only)

- `/proc/meminfo`: `MemTotal`, `MemAvailable`, `SwapTotal`, `SwapFree`.
- `/proc/pressure/{cpu,memory,io}`: `some`/`full` with `avg10`/`avg60`/`avg300`/`total`. A missing file must not be an error.
- `/sys/block/zram*/mm_stat` + `disksize`: stored data, compressed size, RAM used, compression ratio.
- `/proc/loadavg`, CPU count.
- `/proc/<pid>/status`: `Name`, `VmRSS` for the top-N processes. Also try `/proc/<pid>/cgroup` to report the cgroup/container (e.g. the docker container ID), because that is what the agent can act on. Skip unreadable PIDs silently.
- `/proc/vmstat` `oom_kill`: the kernel OOM-kill counter.
- `systemctl is-active earlyoom`, and the last earlyoom journal lines (`journalctl -u earlyoom -n 10 -o cat`, 5 s timeout). Return an empty value if the journal is not readable.

### Assessment

The status is `ok`, `warn` or `critical`, with human-readable `reasons`:

- RAM available < 10% → `critical`; < 20% → `warn`.
- Swap free < 15% (only if swap exists) → `warn`.
- Memory PSI `full avg10` > 10 → `critical`; `some avg10` > 20 → `warn`.
- If the status is not `ok`, add the advice: *"reduce parallel containers/jobs; earlyoom kills the largest process at ~5% free RAM and ~10% free swap"*.

These thresholds fire **before** earlyoom does; that is the whole point.

## 6. MCP surface

### Tools (read-only; set the `readOnlyHint` annotation)

| Tool | Args | Returns |
|---|---|---|
| `health` | – | `status`, `reasons`, memory summary, memory PSI. The description must say *"Call this first, and before starting heavy parallel work."* |
| `memory` | – | RAM/swap in MiB and percent. |
| `pressure` | – | PSI for cpu/memory/io. |
| `zram` | – | Per-device stats and ratio. |
| `load` | – | Load averages, CPU count. |
| `top_memory_processes` | `n` (1–50, default 10) | pid, name, rss_mib, cgroup/container if known. |
| `earlyoom` | – | `active`, `kernel_oom_kill_total`, `recent_log`. |
| `peaks` | `window_s` (default 300) | Worst values seen by the monitor in the window: min RAM available, min swap free, max PSI some/full, status transitions with timestamps. Keep these in a fixed-size ring buffer. |

Return tool results as `text` content containing JSON. Also return `structuredContent` with an `outputSchema` if the spec revision supports it, and hand-write the schemas.

### Resource

- `sysmon://health` (`application/json`): the same payload as the `health` tool. List it in `resources/list`, and serve it through `resources/read`.

### Push

- **Modern:** `subscriptions/listen` with `notifications.resourceSubscriptions` containing `sysmon://health`.
  - Send `notifications/subscriptions/acknowledged` first, carrying only the filter subset you honor (no tools/prompts list changes, since the lists are static).
  - On every status change, send `notifications/resources/updated` with `uri: "sysmon://health"`.
  - Every message carries `_meta["io.modelcontextprotocol/subscriptionId"]` = the JSON-RPC id of the listen request.
  - On server shutdown (SIGTERM), send the graceful completion result (`resultType: "complete"`) and close.
  - HTTP: the listen response is an SSE stream with `X-Accel-Buffering: no`, and a keepalive comment line every 15 s. A client disconnect cancels the subscription.
  - stdio: subscriptions share the channel; support `notifications/cancelled` for them.
- **Legacy:** `GET /mcp` with `Accept: text/event-stream` opens a standalone SSE stream. On a status change, send `notifications/message` (`level`: `info`/`warning`/`critical`, `logger: "sysmon"`, `data`: `{status, reasons}`). On connect, immediately send the current status as the first event, so a reconnecting client is never stale. Ignore `Last-Event-ID`. Accept `logging/setLevel` and `ping`.
- **Monitor loop** (one background thread, shared by all subscribers): sample every `SYSMON_INTERVAL_MS`. **Escalate immediately; de-escalate only after 5 consecutive calmer samples** (hysteresis against flapping). Feed the `peaks` ring buffer. A slow or stuck subscriber must never block the loop: use per-subscriber bounded queues or short send timeouts, and drop dead subscribers.
- **Stretch goal:** follow the earlyoom journal (`journalctl -f -u earlyoom -o json`). When earlyoom actually kills something, push an immediate update and record the kill (victim name, pid, time) in `peaks`.

## 7. Protocol handling (dual-era)

Choose the era per request:

- A request carrying modern `_meta` (`io.modelcontextprotocol/protocolVersion` etc.) or the `MCP-Protocol-Version: 2026-07-28` header → **modern, stateless** handling.
- `initialize` → **legacy** semantics, for the HTTP session or for the stdio process.
- A `GET` to `/mcp` → the legacy SSE stream.

### Modern HTTP requirements

Implement these exactly per the spec:

- Required headers `MCP-Protocol-Version`, `Mcp-Method`, and `Mcp-Name` (the last for `tools/call` and `resources/read`), validated against the body. Decode the `=?base64?…?=` sentinel before comparing. On a mismatch or missing header: `400` with JSON-RPC error `-32020` (`HeaderMismatch`).
- Unsupported version: `400` with `-32022` (`UnsupportedProtocolVersionError`) listing the supported versions.
- Unknown method: `404` with `-32601` and a JSON-RPC error body.
- Every result carries `resultType: "complete"`.
- Implement `server/discover` with the supported versions (`2026-07-28` plus the legacy ones you support), capabilities (tools, resources, subscriptions) and server info.
- Requests without `MCP-Protocol-Version` and without `initialize`: per spec, you may treat them as `2025-03-26`.
- Header names are case-insensitive.

### Both eras

- **Origin check**: if an `Origin` header is present, reject with `403`. CLI clients do not send it; browsers do (DNS-rebinding protection).
- Notifications from the client → `202 Accepted`, empty body.
- Legacy `initialize`: echo the client's requested version if you support it, otherwise answer with your newest legacy version. Never mint `Mcp-Session-Id` (legacy sessions are optional).
- Errors inside a tool → `isError: true` with a message, never a crashed connection.

### HTTP layer

If you hand-roll it (`Socket` + `NetworkStream`, needed anyway for Unix socket support in an AOT binary): HTTP/1.1, `Content-Length` request bodies, `Expect: 100-continue`, reject chunked request bodies with `411`/`400`, `Connection: close` for plain responses, chunked or close-delimited SSE responses. Handle each connection on the thread pool. Test it with `curl` over both TCP and `--unix-socket`.

## 8. systemd unit (`sysmon-mcp.service`)

- `ExecStart=/opt/sysmon/sysmon-mcp --http` with `Environment=SYSMON_LISTEN=tcp://127.0.0.1:8765`. Include a commented Unix socket variant: static user via `sysusers.d` (`u sysmon - -`), `Group=<agent group>`, `RuntimeDirectory=sysmon`, `RuntimeDirectoryMode=0750`.
- TCP variant: `DynamicUser=yes` and `SupplementaryGroups=systemd-journal`. **Do not** add the `docker` group (it is root-equivalent).
- Hardening: `NoNewPrivileges`, empty `CapabilityBoundingSet`, `ProtectSystem=strict`, `ProtectHome`, `PrivateTmp`, `PrivateDevices`, `ProtectKernelModules`, `ProtectControlGroups`, `RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX`.
  - **Do not** use `ProcSubset=pid` or `ProtectProc=invisible`: they hide `/proc/meminfo`, `/proc/pressure`, and other users' processes.
  - Verify that `ProtectControlGroups` does not break reading `/proc/<pid>/cgroup`.
- `OOMScoreAdjust=-500`, `MemoryMax=64M`, `Restart=on-failure`, and `Type=notify` with an `sd_notify` READY signal if it is cheap to implement (plain write to `$NOTIFY_SOCKET`), otherwise `Type=simple`.
- Also provide a `sysusers.d` snippet and a short yip/Dockerfile snippet showing how to install the binary and the unit into the image (multi-stage build: `mcr.microsoft.com/dotnet/sdk:10.0` with `clang` + `zlib1g-dev` → copy only the binary).

## 9. Diagnostics: find out what the clients actually do

At `info` level, log every request to stderr: transport, HTTP method, `MCP-Protocol-Version` header, JSON-RPC method, `clientInfo` (from `_meta` or `initialize`), era chosen, status code, duration. Also log subscription opens and closes and each push sent.

After building, run Claude Code and Copilot CLI against the server and write down in the README which era each one uses, and whether it opens a push stream:

```
claude mcp add --transport http sysmon http://127.0.0.1:8765/mcp
copilot mcp add --transport http sysmon http://127.0.0.1:8765/mcp
```

Use `--header "Authorization: Bearer <token>"` if a token is set. Also test whether either client can reach a Unix socket. If neither can, document a `socat` bridge as a fallback. If you cannot run the clients yourself, write the exact steps for me to run.

## 10. Tests

- **Unit tests** (xUnit, separate project, not AOT): parsers fed with fixture files of `/proc/meminfo`, PSI, `mm_stat`, `vmstat` and `status`; the assessment thresholds; the hysteresis state machine; header validation (incl. base64 sentinel); era selection.
- **Integration script** (`tests/integration.sh`, bash + curl + jq) against the published AOT binary, for TCP **and** Unix socket:
  - modern `server/discover`, `tools/list`, `tools/call health`, `resources/read`;
  - header mismatch → 400/-32020; bad version → 400/-32022; unknown method → 404/-32601;
  - `Origin` → 403; wrong or missing token → 401;
  - legacy `initialize` → `tools/call`;
  - legacy `GET` stream receives the initial status event;
  - modern `subscriptions/listen` receives the ack and then keepalives;
  - stdio mode: pipe a modern and a legacy session through the binary.
- **Pressure test** (`tests/pressure.sh`, documented, run manually on the VM): use `stress-ng --vm` or a few `python3 -c` memory hogs in containers to push the VM toward earlyoom. Record when `warn`/`critical` pushes arrive relative to the earlyoom kill, and confirm that the service itself survives.

## 11. Deliverables

1. Source tree (`src/SysMon/…`, `tests/…`) that builds with `dotnet publish -c Release -r linux-x64` with **zero warnings**.
2. `sysmon-mcp.service`, the `sysusers.d` snippet, and the Dockerfile/yip snippet.
3. `README.md`: what it does, configuration table, install steps, client setup for Claude Code and Copilot CLI, the observed client behavior (section 9), threshold tuning, and security notes.
4. An `AGENTS.md`/`CLAUDE.md` snippet for the agent VMs: *"Before starting heavy parallel work (many containers, parallel builds/tests), call `sysmon.health`. If the status is `warn`, reduce parallelism; if `critical`, stop starting new work and wait until it is `ok`."*
5. A short report: SDK vs hand-rolled decision, binary size, idle RSS, spec points you deviated from or could not verify, open questions.

## 12. Working rules

- Work in small, verifiable steps and run the tests after each one. Commit in logical units.
- Do not invent spec details: if something is unclear, read the spec page; if it is still unclear, pick the conservative option and list it in the report.
- Do not add write or mutating tools of any kind. The server stays read-only.
