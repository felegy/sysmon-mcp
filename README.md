# sysmon-mcp

[![CI](https://github.com/felegy/sysmon-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/felegy/sysmon-mcp/actions/workflows/ci.yml)

A small, read-only **MCP server** that reports Linux system health (memory, swap, PSI, zram, load,
earlyoom) to AI coding agents such as **Claude Code** and **GitHub Copilot CLI**. It also pushes a notification
when the health status changes. Agents can then reduce parallel work (Docker containers, builds, test suites)
**before** earlyoom kills it.

It is a single **.NET 10 Native AOT** binary with no runtime dependencies (version 0.10.0, see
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
- **Tools** (all read-only). Results are JSON in `text` content, plus `structuredContent` for the modern era and legacy
  `2025-06-18`/`2025-11-25`. A failing tool returns `isError: true`, never a crash. All arguments and fields:
  [`docs/tools.md`](docs/tools.md).

  | Tool | Returns |
  |---|---|
  | `health` | The status (`ok`/`warn`/`critical`) with its reasons and the figures behind it. *Call first.* |
  | `memory`, `pressure`, `zram`, `load` | RAM and swap, PSI, zram devices, load averages |
  | `disk` | Free space and inodes of the writable real filesystems |
  | `top_memory_processes` | The largest processes by RSS, with their container |
  | `containers` | Memory, CPU, IO and limits per container, from cgroup v2 files |
  | `earlyoom` | Recent kills by earlyoom and the kernel OOM killer, and who the victims were |
  | `peaks` | The worst values of the last seconds to one hour |
  | `events` | Status changes, kills and service starts of the last 48 h |
  | `describe` | The full explanation of another tool |

  The tool list and the default results are kept short, because they take up the agent's context: `detail: true` returns every
  field of `health`, `containers` and `events`, `describe` explains the fields, and `SYSMON_TOOLS` limits the list. See
  [`docs/tools.md`](docs/tools.md#tool-reference).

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
  this boot) keeps the kernel OOM kills; see [Kernel OOM kills](docs/tools.md#kernel-oom-kills).

## Health status

| Status | Raised by |
|---|---|
| `critical` | RAM available below 10%, memory stalls (PSI `full` over 10), a disk below 5%, a watched cgroup at or stalled at its limit |
| `warn` | RAM below 20% or falling fast, swap below 15%, memory PSI `some` over 20, IO PSI while a disk is congested, a disk or its inodes below 10%, a watched cgroup near its limit |

A worse status applies at once; it clears after 5 consecutive calmer samples. `SYSMON_THRESHOLDS` changes the limits,
`SYSMON_WATCH_CGROUPS` adds the agents' own slice and `SYSMON_DISK_EXCLUDE` hides small system partitions. The exact rules,
every threshold and the measurements behind the defaults: [`docs/health.md`](docs/health.md).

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
| `SYSMON_THRESHOLDS` | built-in | See [Threshold tuning](docs/health.md#threshold-tuning) |
| `SYSMON_DISK_EXCLUDE` | `/oem,/boot/efi,/boot/efi/*` | Mount points that `health` and `peaks` ignore; see [Disk exclusion](docs/health.md#disk-exclusion). **Unlike the other variables an empty value counts**: it excludes nothing. An entry that is not an absolute path is a configuration error (exit 2). |
| `SYSMON_WATCH_CGROUPS` | empty: nothing watched | Comma-separated cgroups to watch next to the host: an absolute path below the cgroup2 root (`/user.slice/user-1001.slice`) or a systemd slice name (`user-1001.slice`, expanded the systemd way; `-.slice` is the root). Anything else (`foo.service`, a `..` segment) is dropped with one warning at startup, never an error. See [Watching the agent slice](docs/health.md#watching-the-agent-slice). |
| `SYSMON_TOOLS` | unset: all tools | Comma-separated tool names to list in `tools/list`, for example `health,containers,earlyoom`; `describe` is always listed. The other tools can still be called by name. An unknown name is a configuration error (exit 2). |
| `STATE_DIRECTORY` | set by systemd | Directory of `events.jsonl` (with `StateDirectory=`; the first entry if several). Wins over `SYSMON_STATE_DIR`. See [Event history](docs/tools.md#event-history). |
| `SYSMON_STATE_DIR` | unset: events in memory only | Absolute path of the state directory for `events.jsonl` when systemd does not set `STATE_DIRECTORY`; a relative path is a configuration error (exit 2). A directory that is missing or not writable at start is not an error: one `warn`, then memory only. |
| `NOTIFY_SOCKET` | set by systemd | sd_notify: `READY=1` once the listener is bound (or, in stdio mode, once the transport starts) and `STOPPING=1` when shutdown begins. A path or `@abstract` name; unset means no notification. |

The commands the `earlyoom` tool runs (`systemctl`, `journalctl`; from `/usr/bin`, `/bin` or, on NixOS, `/run/current-system/sw/bin`) get a copy of the environment without `NOTIFY_SOCKET`, `WATCHDOG_USEC`, `WATCHDOG_PID`, `LISTEN_PID`, `LISTEN_FDS` and `LISTEN_FDNAMES`, so a child cannot send sd_notify datagrams (with `NotifyAccess=main` systemd logs "Got notification message from PID ..., but reception only permitted for main PID") or take over the service's sockets. `SYSMON_TOKEN` is removed too. Everything else is passed on unchanged.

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

### Client hooks

`sysmon-mcp --hook <claude|copilot> <pre-tool-use|post-tool-use> [--config FILE]` runs as a tool-call hook of the client and asks the running
service. At `warn` the agent gets a short context text once, at `critical` a shell command that starts heavy work is refused
(looking at and stopping containers stays possible), and an OOM kill is explained once. It always exits 0 and fails open.
This is the main way a warning reaches an agent, because no tested client opens a push stream. Rules, variables and
installation: [`docs/hooks.md`](docs/hooks.md).

## Build

Requirements: the .NET SDK pinned in [`global.json`](global.json) (`10.0.400`, `rollForward: latestPatch`, so any
`10.0.4xx` works), `clang` and `zlib1g-dev` (the Native AOT toolchain).

```bash
dotnet publish src/SysMon/SysMon.csproj -c Release -r linux-x64     # also linux-arm64
```

The binary is `src/SysMon/bin/Release/net10.0/linux-x64/publish/sysmon-mcp` (next to a `.dbg` symbol file that you
do not need to ship). The build has zero warnings (warnings are errors) and no reflection-based JSON.

Measured on x64 (approximate): binary **4.6 MiB** (4,787,592 bytes, with the hook regex), idle **RSS about 7 MB** (HTTP mode, a few seconds after
start, no clients). `--version` prints `0.10.0`, plus `+<git commit>` when built in a git checkout. The images and bundles built by CI carry it too; a local `docker build` can pass `--build-arg SOURCE_REVISION=$(git rev-parse HEAD)` (without it the bare version is printed).

```bash
dotnet test        # unit tests (xUnit, Microsoft.Testing.Platform)
```

Prebuilt `linux-x64` and `linux-arm64` binaries are attached to each
[GitHub Release](https://github.com/felegy/sysmon-mcp/releases) as `sysmon-mcp-<version>-linux-<arch>.tar.gz`,
together with `SHA256SUMS`. Verify a download with `sha256sum -c --ignore-missing SHA256SUMS` and
`gh attestation verify <tarball> --repo felegy/sysmon-mcp` (build provenance).

## Deployment

```bash
sudo install -d -m 0755 -o root -g root /opt/sysmon
sudo install -m 0755 -o root -g root sysmon-mcp /opt/sysmon/sysmon-mcp
sudo install -m 0644 deploy/systemd/sysmon-mcp.service /etc/systemd/system/sysmon-mcp.service
sudo systemctl daemon-reload
sudo systemctl enable --now sysmon-mcp
```

The unit is hardened and listens on loopback only. [`docs/deployment.md`](docs/deployment.md) covers the Unix socket variant,
the token, the container image, [Kairos](docs/deployment.md#kairos-immutable-os), how to protect agent processes from
earlyoom, and what was measured on the test VM.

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

Which protocol era each client uses, and what the hooks did under real memory pressure, was measured:
[`docs/clients.md`](docs/clients.md).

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
mcp health
mcp health '{"detail":true}' | jq '{psi_memory, disks, server_rss_mib}'
mcp top_memory_processes '{"n":5}'
mcp containers '{"limit":50}' | jq '.containers[] | select(.oom_kills > 0)'
mcp earlyoom | jq '{journal, kernel_journal, kills: [.kills[] | {at, killer, name, constraint, memory_max_mib}]}'
mcp peaks '{"window_s":3600}' | jq '{worst_status, max_ram_drop_pp, max_server_rss_mib, kernel_oom_kills}'
mcp events '{"kind":"kill","limit":20}' | jq '[.events[].kill.name]'
/usr/local/bin/sysmon-mcp --version
```

The full guide covers the examples for all twelve tools, a check of a container memory-limit (memcg) kill by the
kernel OOM killer, a manual `--hook` run and the common errors (401, `-32020` header mismatch, connection refused):
[`docs/curl-testing.md`](docs/curl-testing.md), or as one web page,
[`docs/curl-testing.html`](docs/curl-testing.html) (download it and open it in a browser; it has no external
resources and follows the light or dark setting).

## Agent guidance

Add this to `AGENTS.md` / `CLAUDE.md` on agent VMs:

> Before starting heavy parallel work (many containers, parallel builds/tests), call `sysmon.health`. If the status is `warn`, reduce parallelism; if `critical`, stop starting new work and wait until it is `ok`.

The tool is named `health` on the server `sysmon`. The server sends the same advice in its `instructions` field.
None of Claude Code, Copilot CLI and Codex CLI opens a push stream (see [Observed client behavior](docs/clients.md)), so the primary channel
is the [client hooks](docs/hooks.md#client-hooks---hook) on Claude Code and Copilot CLI, which put the status into the agent's context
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
  | Concurrent connections | 64; then the connection that has waited longest for its request is dropped, or, if all are being served, the new one gets 503 |
  | Request body bytes held at once | 8 MiB across all connections (bodies up to 16 KiB do not count), in buffers rented from a private pool; a request that does not fit gets 503 with `Retry-After: 1` |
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
- **No command lines or environments:** the server never reads `/proc/<pid>/cmdline` or `/proc/<pid>/environ`. A process is identified by `comm`, `status` (`Name`, `PPid`, `Uid`, `VmRSS`) and `cgroup` only (see [Identifying killed processes](docs/tools.md#identifying-killed-processes)). The command line that earlyoom (1.8 and later) writes into its kill log is cut from `recent_log`.
- **Client hooks:** `--hook` is read-only like the service. It runs as the agent user, so it has that user's rights and
  nothing more; it only talks to the service and writes a small state file per client session under `$XDG_RUNTIME_DIR/sysmon-hook/` (0700).
  It can only add context text or deny a tool call (a heavy shell command at `critical`); it cannot run or change
  anything. The installed hooks take their settings from a root-owned file (`--config`), not from the environment, which a
  project can set. They guard against mistakes, not against a hostile agent: whoever controls the environment of the client can
  still stop a program from working. It always exits 0 and fails open. The token reaches it through `SYSMON_TOKEN_FILE`, never
  through the world-readable config.
- **Who answers the hooks:** over loopback TCP a hook talks only to a listener of root, a system or systemd dynamic user, or its own
  user, because any user can listen on port 8765 while the service is down. On shared machines prefer the
  [Unix socket variant](docs/deployment.md#deployment-systemd).
- **Child programs:** `journalctl` and `systemctl` are started from fixed system directories with `/` as the working directory,
  never from `PATH` or the project directory, and without the token in their environment.
- **The `docker` group is root-equivalent.** "The agent cannot stop or change the service" holds only if the agent user
  is not in the `docker` group. On VMs where agents run containers it is, so the service then guards against mistakes,
  not against a hostile agent (the same holds for the hooks: such an agent can also stop them from asking).

## Tests

| Command | Covers |
|---|---|
| `dotnet test` | The unit tests (xUnit): `/proc`, `/proc/diskstats` and cgroup fixture parsers, thresholds, hysteresis, health assessment, peaks ring, header validation (including the base64 sentinel), era selection, MCP dispatch and tools, HTTP reader and server, stdio transport, push hub, event store and recorder, configuration, listen addresses, logging, sd_notify, client hooks |
| `bash tests/integration.sh [binary]` | 83 checks against the published AOT binary (default path under `src/SysMon/bin/Release/net10.0/linux-x64/publish/`): `SYSMON_WATCH_CGROUPS` (`watched` empty by default, the cgroup2 root present), TCP, Unix socket and TCP with token (both eras, error codes, Origin, token, push streams, keepalive), stdio (modern and legacy), sd_notify (`READY=1`, `STOPPING=1`), `--hook` (deny, context, fail open), the GC budget (a 20 s `top_memory_processes` loop keeps VmHWM under 40 MiB, with and without an emulated 128 MiB gen0 budget; `health` and `peaks` report the server RSS). Needs `bash`, `curl`, `jq`; the sd_notify part needs `socat` and is skipped without it |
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
docs/                           tools, health rules, hooks, deployment, observed clients, curl guide
docs/poc/                       the original proof of concept
Dockerfile                      chiseled Ubuntu 24.04 image
```

## Spec deviations

Deviations from [`sysmon-mcp-agent-prompt.md`](sysmon-mcp-agent-prompt.md) and from the MCP specification, or points the
specification leaves open:

- **`resources.subscribe` instead of a `subscriptions` capability.** The `2026-07-28` `ServerCapabilities` has no
  `subscriptions` key, so modern `server/discover` advertises `resources: {subscribe: true}`. The legacy `initialize`
  result keeps `resources: {}`, because legacy `resources/subscribe` is not implemented.
- **No JSON-RPC batches.** The legacy revision `2025-03-26` says a server must accept a batch (a JSON array of messages); the
  next revision removed batching. This server answers a batch with `-32600` in every era. No client seen so far sends one.
- **Notifications are accepted without modern headers.** A notification POST (any era) is never validated and gets `202`.
- **`Last-Event-ID` is ignored.** A reconnecting legacy `GET` stream starts with the current status. There is no replay.
- **Legacy push over stdio.** After `initialize` on stdio, `notifications/message` lines are pushed on stdout without
  a separate stream (stdio has no `GET`). Legacy sessions exist only there.
- **`status` is the worse of two values** (fresh sample and monitor state), see [Health assessment](docs/health.md#health-assessment).
- **A request with neither era marker is legacy `2025-03-26`**, and `initialize` with no version header is not special.
- **`logging/setLevel` and `ping`** are accepted in the legacy era and do nothing.
- **List-changed flags in `subscriptions/listen` are never honored** (the tool and resource lists are static).
- **Stretch goal not implemented:** pushing on an earlyoom kill (the journal is followed only to serve the `earlyoom` tool; see Features).
- **No `-aot` runtime-deps tag:** the Dockerfile uses `10.0-noble-chiseled` because `10.0-noble-chiseled-aot` does not exist.
- **Version string:** `--version` includes `+<commit>` in a git checkout.
- Verified on a test VM and with Claude Code, Copilot CLI and Codex CLI: see [Deployment](docs/deployment.md) and [Observed client behavior](docs/clients.md).

## License

[MIT](LICENSE).
