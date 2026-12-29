# Testing sysmon-mcp from the command line with curl

This guide calls a running sysmon-mcp over HTTP with `curl` and `jq`, without an MCP client. Every command was run
against the published binary. All calls use the modern protocol era (`2026-07-28`), which is stateless: there is no
`initialize` handshake and no session, so each call is one `curl`. The same guide as a single web page:
[`curl-testing.html`](curl-testing.html).

Contents:

1. [Setup](#1-setup)
2. [Discovery: `server/discover` and `tools/list`](#2-discovery-serverdiscover-and-toolslist)
3. [A raw `tools/call` and the `mcp` helper](#3-a-raw-toolscall-and-the-mcp-helper)
4. [An example for every tool](#4-an-example-for-every-tool)
5. [The version of the binary](#5-the-version-of-the-binary)
6. [Checking a container memory-limit kill](#6-checking-a-container-memory-limit-kill)
7. [Checking a client hook by hand](#7-checking-a-client-hook-by-hand)
8. [Common errors](#8-common-errors)

## 1. Setup

You need `curl` and `jq`, and a service that listens on TCP (the default is `tcp://127.0.0.1:8765`). For a Unix
socket add `--unix-socket /run/sysmon/sysmon.sock` to every `curl` and use `http://localhost/mcp` as the URL.

```bash
URL=http://127.0.0.1:8765/mcp
MV=2026-07-28
```

If the service has a token (`SYSMON_TOKEN` in the service's environment file, for example
`/usr/local/etc/sysmon-mcp.env`, which only root can read), every request must send it as a bearer token. The
hook token file `/usr/local/etc/sysmon-mcp-hook.token` holds that same token alone (owner `root`, group the agents'
group, mode `0640`); it must match the server's `SYSMON_TOKEN`. Read it into a variable without printing it:

```bash
# you are in the token file's group:
TOKEN=$(cat /usr/local/etc/sysmon-mcp-hook.token)
# otherwise:
TOKEN=$(sudo cat /usr/local/etc/sysmon-mcp-hook.token)
```

If the service has no token, no `Authorization` header is needed: drop that line from the commands below.

Never `echo "$TOKEN"`, and do not paste a command line with the token typed out into a shared log, a chat or a
ticket. A token typed on the command line lands in the shell history and in the process list. Reading it into a
variable from the file avoids both. `set +o history` (bash) or `unset HISTFILE` keeps an interactive session out
of the history file.

The `_meta` fragment every modern request carries in its `params`:

```bash
META='"_meta":{"io.modelcontextprotocol/protocolVersion":"'$MV'","io.modelcontextprotocol/clientCapabilities":{}}'
```

Besides the body, the modern era needs these headers, and the server compares them with the body: `MCP-Protocol-Version`
(equal to the `_meta` version), `Mcp-Method` (equal to the JSON-RPC method) and, for `tools/call`, `Mcp-Name` (equal to
the tool name in the body).

## 2. Discovery: `server/discover` and `tools/list`

```bash
curl -sS "$URL" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: server/discover' \
  -d '{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{'"$META"'}}' | jq .
```

The result lists `supportedVersions`, the server name and version, and its `instructions`. To see only the versions:
append `| jq '.result.supportedVersions'` instead of `| jq .`.

```bash
curl -sS "$URL" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: tools/list' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{'"$META"'}}' | jq -r '.result.tools[].name'
```

This prints the 12 tool names (`health`, `memory`, `pressure`, `zram`, `load`, `top_memory_processes`, `earlyoom`,
`peaks`, `disk`, `containers`, `events`, `describe`, in the server's order; fewer if the service sets `SYSMON_TOOLS`).
Use `jq '.result.tools[] | {name, inputSchema}'` to see the arguments.

## 3. A raw `tools/call` and the `mcp` helper

A raw call of `health`. Note `Mcp-Name: health` next to `"name":"health"`:

```bash
curl -sS "$URL" \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: tools/call' -H 'Mcp-Name: health' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"health","arguments":{},'"$META"'}}' \
  | jq '.result.structuredContent'
```

The tool result is in `.result.structuredContent` (and as text in `.result.content[0].text`). A protocol error is in
`.error`. A tool that fails has `.result.isError == true` and no `structuredContent`; the helper then prints `.result`.

A shell function removes the repetition. Put it in your shell (bash or zsh) after the setup variables:

```bash
mcp() {  # mcp <tool> [arguments-json]
  local tool=$1 args=${2:-'{}'}
  curl -sS "$URL" \
    -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
    -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: tools/call' -H "Mcp-Name: $tool" \
    -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"'"$tool"'","arguments":'"$args"','"$META"'}}' \
    | jq '.result.structuredContent // .error // .result'
}
```

`mcp health` is now the same call as above. The arguments are a JSON object in single quotes, for example
`mcp peaks '{"window_s":600}'`.

## 4. An example for every tool

The arguments are the ones in the server's input schemas (`tools/list` shows them). A number out of range is clamped. A
wrong `sort` or `kind` is a tool error. `health`, `containers` and `events` answer in a short form; `"detail":true` returns every
field.

### describe

```bash
mcp describe '{"tool":"health"}' | jq -r .description
```

### health

```bash
mcp health
mcp health | jq '{status, reasons}'
mcp health '{"detail":true}' | jq '{psi_memory, disks, server_rss_mib, server_rss_peak_mib}'
```

`server_rss_mib` and `server_rss_peak_mib` are the server's own resident memory and its peak (MiB). `last_kill_at` is
the timestamp of the newest earlyoom or kernel OOM kill the journal followers know, or `null`; the short form
leaves it out if there is none. `notes` are informational lines that never change the status.

### memory, pressure, zram, load

```bash
mcp memory
mcp pressure
mcp zram
mcp load
```

### top_memory_processes (`limit`, 1 to 50, default 10)

```bash
mcp top_memory_processes '{"limit":5}'
mcp top_memory_processes '{"limit":20}' | jq -r '.processes[] | "\(.rss_mib)\t\(.name)\t\(.container_id // "-")"'
```

### containers (`limit`, 1 to 50, default 10; `sort`: `memory`, `cpu` or `io`)

```bash
mcp containers '{"limit":5,"sort":"cpu"}'
mcp containers '{"limit":50}' | jq -r '.containers[] | "\(.id)\t\(.memory_current_mib) MiB\tmax \(.memory_max_mib)\toom_kills \(.oom_kills // 0)"'
mcp containers '{"limit":50}' | jq '.containers[] | select(.oom_kills > 0)'
```

On a machine without containers the list is empty and `note` says why.

### disk

```bash
mcp disk
mcp disk | jq -r '.mounts[] | "\(.mount)\t\(.avail_pct)% free\t\(.fs_type)"'
```

### earlyoom

```bash
mcp earlyoom
mcp earlyoom | jq '{active, journal, kernel_journal, kernel_oom_kill_total}'
mcp earlyoom | jq '.kills[] | {at, killer, name, rss_mib, constraint, memory_max_mib, container_id}'
```

`journal` and `kernel_journal` tell where the kill list came from: `following`, `read`, `unreadable` or `absent`. If
either is `unreadable` or `absent`, an empty `kills` does not mean there were no kills. `killer` is `earlyoom` or
`kernel`; `constraint` (`memcg` or `global`) and `memory_max_mib` are set for kernel kills.

### peaks (`window_s`, 1 to 3600, default 300)

```bash
mcp peaks '{"window_s":600}'
mcp peaks '{"window_s":3600}' | jq '{worst_status, min_ram_available_pct, max_ram_drop_pp, max_server_rss_mib, kernel_oom_kills}'
mcp peaks '{"window_s":3600}' | jq '.containers[] | select(.oom_kills > 0)'
```

### events (`window_s`, 1 to 172800, default 86400; `kind`: `status`, `kill`, `service` or `all`; `limit`, 1 to 500, default 10)

```bash
mcp events '{"limit":10}'
mcp events '{"limit":1,"detail":true}' | jq '{persistent, retention_s, snapshot: .events[0].snapshot, dropped_total}'
mcp events '{"kind":"status","window_s":3600}' | jq -r '.events[] | "\(.at)  \(.from) -> \(.to)"'
mcp events '{"kind":"kill","limit":20}' | jq '.events[] | {at, killer: .kill.killer, name: .kill.name, constraint: .kill.constraint}'
```

`persistent` is `true` when the events are kept in the state directory and survive a restart, and `false` when they
are in memory only. The short form shows it only when it is `false`.

## 5. The version of the binary

This is a plain call of the binary, not an MCP request:

```bash
/usr/local/bin/sysmon-mcp --version
```

It prints `sysmon-mcp <version>+<commit>` and exits 0. Use the path of your binary.

## 6. Checking a container memory-limit kill

This check makes the **kernel OOM killer really run**, but only inside the throwaway container: a process that
allocates more than the container's 200 MiB limit is killed. It needs permission to run `docker` and a service that
can read the kernel journal (`kernel_journal` is `following`). Nothing outside the container is affected.

```bash
docker run --rm --memory 200m --memory-swap 200m alpine:3.20 \
  sh -c 'x=$(head -c 300000000 /dev/zero | tr "\0" a)'
echo "exit $?"
```

The exit status is 137 (SIGKILL). Give the journal followers a second, then ask:

```bash
mcp earlyoom | jq '.kills[-1] | {at, killer, name, constraint, memory_max_mib, container_id}'
mcp peaks '{"window_s":300}' | jq '{kernel_oom_kills, oom: [.containers[] | select(.oom_kills > 0) | {id, oom_kills, memory_peak_mib}]}'
mcp events '{"kind":"kill","limit":1}' | jq '.events[0].kill | {killer, constraint, memory_max_mib}'
```

Expect `killer: "kernel"`, `constraint: "memcg"`, `memory_max_mib: 200`, and the container with `oom_kills` of 1 or
more in `peaks`. If `kills` is empty, check `kernel_journal`: when it is `absent` or `unreadable`, the service cannot
see kernel messages (for example, no `journalctl`, or the service user may not read the journal). The kernel's own counters still move: `kernel_oom_kill_total` in `earlyoom` and `kernel_oom_kills` in `peaks`
rise by one, but without the journal there is no victim, constraint or container in the lists.

## 7. Checking a client hook by hand

The `--hook` mode is what Claude Code and Copilot CLI run around each tool call. You can feed it a sample event. It
asks the running service for `health`, prints one JSON object or nothing, and **always exits 0**. A fresh
`XDG_RUNTIME_DIR` gives it an empty hook state, so it neither reads nor changes the state of real agents:

```bash
HS=$(mktemp -d)
printf '%s' '{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}' |
  XDG_RUNTIME_DIR=$HS \
  SYSMON_TOKEN_FILE=/usr/local/etc/sysmon-mcp-hook.token \
  SYSMON_LISTEN=tcp://127.0.0.1:8765 \
  /usr/local/bin/sysmon-mcp --hook claude post-tool-use
echo "exit $?"
rm -r "$HS"
```

When the status is `ok` and no new kill happened, the output is empty and the exit status is 0. At `warn` or
`critical` the output is one JSON object of the form
`{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"..."}}`. A pre-hook (`pre-tool-use`) at
`critical` denies a heavy command such as `docker run x` with `"permissionDecision":"deny"`. If the service is down
or the token is wrong, the hook prints one line on stderr, nothing on stdout, and still exits 0. 

## 8. Common errors

| Symptom | Cause and fix |
|---|---|
| HTTP 401, the body is empty and `jq` prints nothing | The token is missing or wrong. Check `TOKEN` is set (`[ -n "$TOKEN" ] && echo set`), and that the hook token file matches the service's `SYSMON_TOKEN`. Use `curl -i` to see the status line. |
| HTTP 400, error code `-32020` | A header does not match the body: `Mcp-Method` differs from `method`, `Mcp-Name` differs from `params.name` (a typo), a header is missing, or `MCP-Protocol-Version` is sent without the `_meta` version. |
| HTTP 400, error code `-32022` | The version is not supported. Use `MV=2026-07-28`. |
| HTTP 200, error code `-32602`, `Unknown tool` | No tool has this name. `tools/list` shows the names. |
| HTTP 404, error code `-32601` | Unknown method. Check the spelling (`tools/call`, `tools/list`, `server/discover`). |
| `curl: (7) Failed to connect` | The service is not running, or listens elsewhere. Check `systemctl status sysmon-mcp` and `SYSMON_LISTEN` (a Unix socket needs `--unix-socket`). |
| HTTP 403 | The request has an `Origin` header (CLI clients do not send one), or its `Host` is not `localhost`, `127.0.0.1`, `[::1]` or the bound address: add the name to `SYSMON_ALLOWED_HOSTS`. |
| `.result.isError` is `true` | The tool failed: read `.result.content[0].text`, for example an invalid `sort` value for `containers`. The helper prints `.result` in this case. |

Legacy era: a request with neither the `MCP-Protocol-Version: 2026-07-28` header nor the `_meta` version is treated
as legacy `2025-03-26`, which has no `structuredContent`. A `tools/call` without the modern markers therefore works,
but its answer is only text in `.result.content[0].text`. Send the version header and the `_meta` fragment to get
`structuredContent`.
