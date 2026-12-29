# Configuration

The command line, every environment variable of the service, and the logs. The short version is in the
[README](../README.md#environment-variables). The variables of the hooks are in the [hooks guide](hooks.md#client-hooks---hook).

## Command line

```
sysmon-mcp                 # stdio transport (the agent spawns it)
sysmon-mcp --http [ADDR]   # HTTP transport; ADDR overrides SYSMON_LISTEN (default tcp://127.0.0.1:8765)
sysmon-mcp --check         # print one health JSON and exit; exit code 1 on critical
sysmon-mcp --version
sysmon-mcp --help          # print the usage text; -h is the same
```

`--version`, `--help` and `--check` must be the only argument. `--http` takes an optional address (an argument
starting with `--` is not taken as the address). Any other argument is an error.

| Exit code | Meaning |
|---|---|
| 0 | Normal stop (SIGTERM/SIGINT, or stdin EOF in stdio mode); `--check` with status `ok` or `warn`; `--version`; `--help` (usage text on stdout) |
| 1 | HTTP mode: cannot listen (address in use, path is not a socket, permission denied). `--check`: status is `critical` |
| 2 | Configuration error (bad argument or environment value); the error and the usage text go to stderr |

## Environment variables

The server reads only these variables; it never enumerates the environment. An empty
value counts as unset, except for `SYSMON_DISK_EXCLUDE` and `SYSMON_DISK_CRITICAL`.

| Variable | Default | Meaning |
|---|---|---|
| `SYSMON_LISTEN` | unset: stdio | `tcp://127.0.0.1:8765`, `tcp://[::1]:8765`, `tcp://localhost:8765`, `unix:///run/sysmon/sysmon.sock` or a bare absolute path. Only IP literals and `localhost` (no DNS). Setting it enables HTTP mode. Unix paths are at most 107 bytes. |
| `SYSMON_SOCKET_MODE` | `660` | Octal mode of the Unix socket file, `0`..`0777`; anything else is a configuration error (exit 2) |
| `SYSMON_TOKEN` | unset | Optional bearer token; every HTTP request must send `Authorization: Bearer <token>`. Never logged. |
| `SYSMON_ALLOWED_HOSTS` | unset | Comma-separated host names or IP addresses, without port or wildcard, that are accepted in the `Host` header in addition to the defaults; see [Security](security.md). A bad entry is a configuration error (exit 2). |
| `SYSMON_INTERVAL_MS` | `1000` | Sampling interval; numbers are clamped to 200..60000; a non-number is a configuration error |
| `SYSMON_LOG_LEVEL` | `info` | `debug` / `info` / `warn` / `error` (case-insensitive); anything else is a configuration error |
| `SYSMON_THRESHOLDS` | built-in | See [Threshold tuning](health.md#threshold-tuning) |
| `SYSMON_DISK_CRITICAL` | `/,/home,/home/*,/root,/tmp,/var,/var/*,/usr,/usr/*,/opt,/srv` | Mount points whose disk can turn `health` `critical`; other disks only `warn`. See [Disks that can be critical](health.md#disks-that-can-be-critical). An empty value counts too: no disk is ever `critical`. An entry that is not an absolute path is a configuration error (exit 2). |
| `SYSMON_DISK_EXCLUDE` | `/oem,/boot,/boot/efi,/boot/efi/*` | Mount points that `health` and `peaks` ignore; see [Disk exclusion](health.md#disk-exclusion). **Unlike the other variables an empty value counts**: it excludes nothing. An entry that is not an absolute path is a configuration error (exit 2). |
| `SYSMON_WATCH_CGROUPS` | empty: nothing watched | Comma-separated cgroups to watch next to the host: an absolute path below the cgroup2 root (`/user.slice/user-1001.slice`) or a systemd slice name (`user-1001.slice`, expanded the systemd way; `-.slice` is the root). Anything else (`foo.service`, a `..` segment) is dropped with one warning at startup, never an error. See [Watching the agent slice](health.md#watching-the-agent-slice). |
| `SYSMON_TOOLS` | unset: all tools | Comma-separated tool names to list in `tools/list`, for example `health,containers,earlyoom`; `describe` is always listed. The other tools can still be called by name. An unknown name is a configuration error (exit 2). |
| `STATE_DIRECTORY` | set by systemd | Directory of `events.jsonl` (with `StateDirectory=`; the first entry if several). Wins over `SYSMON_STATE_DIR`. See [Event history](tools.md#event-history). |
| `SYSMON_STATE_DIR` | unset: events in memory only | Absolute path of the state directory for `events.jsonl` when systemd does not set `STATE_DIRECTORY`; a relative path is a configuration error (exit 2). A directory that is missing or not writable at start is not an error: one `warn`, then memory only. |
| `NOTIFY_SOCKET` | set by systemd | sd_notify: `READY=1` once the listener is bound (or, in stdio mode, once the transport starts) and `STOPPING=1` when shutdown begins. A path or `@abstract` name; unset means no notification. |

The commands the `earlyoom` tool runs (`systemctl`, `journalctl`; from `/usr/bin`, `/bin` or, on NixOS, `/run/current-system/sw/bin`) get a copy of the environment without `NOTIFY_SOCKET`, `WATCHDOG_USEC`, `WATCHDOG_PID`, `LISTEN_PID`, `LISTEN_FDS` and `LISTEN_FDNAMES`, so a child cannot send sd_notify datagrams (with `NotifyAccess=main` systemd logs "Got notification message from PID ..., but reception only permitted for main PID") or take over the service's sockets. `SYSMON_TOKEN` is removed too. Everything else is passed on unchanged.

## Logs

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

`earlyoom journal follower restarting` and `kernel journal follower restarting` (`warn`; `reason`, `retry_in_s`) mean that
the `journalctl` child ended or could not be started. The service tries again after 2 s, then less often, up to once per
60 s. Not every retry is logged: a reason gets one line, and another one only after a different reason or after a child
that ran for at least 30 s.

`no pressure data` (`warn`; `detail`, `try`), once at the start: the kernel gives no PSI, so `health` cannot check memory, IO and CPU
pressure. See [No pressure data](health.md#health-assessment).

`error dropped` (`warn`; `place`, `error`) means that a step failed that the service can do without, and that its result
is lost. The service goes on. `error` is only the type of the error, because its text may hold a path or data. Each place
logs its first failure, then at most one per hour, so one line can stand for many failures.

| `place` | What is lost |
|---|---|
| `container_rates` | container rates and the container rows of `peaks`, for that sample |
| `status_event`, `service_event`, `kill_event` | an event of the `events` tool |
| `top_processes` | the processes in the snapshot of an event |
| `process_snapshot` | the process list that identifies a victim which is already gone |
| `kill_identity` | who a process killed by earlyoom was |
| `kill_lookup` | the same, when a tool or an event asks for it |
| `kernel_kill_identity` | who a process killed by the kernel was, and the memory limit of its cgroup |
| `earlyoom_kill`, `kernel_kill` | the rest of the work for a new kill |

`monitor error` (`warn`; `error`) means that a sample could not be taken or judged, or that its result could not be passed on.
The service goes on with the next sample. Each type of error is logged once, then at most once per hour. With
`SYSMON_LOG_LEVEL=debug` every failure is logged with its text (`monitor error text`), which may hold a path or data.
