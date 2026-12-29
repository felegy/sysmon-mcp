# Clients

How to connect Claude Code, Copilot CLI and Codex CLI, and what they really do, as measured. The short version is in the
[README](../README.md#connect-your-agent).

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
claude mcp add sysmon -- /usr/local/bin/sysmon-mcp
claude mcp add sysmon -- docker run -i --rm sysmon-mcp
```

If a client cannot reach a Unix socket, bridge it to loopback TCP:

```bash
socat TCP-LISTEN:8765,bind=127.0.0.1,fork,reuseaddr UNIX-CONNECT:/run/sysmon/sysmon.sock
```

The bridge makes the socket reachable from a browser, and the server does not check `Host` on a Unix socket by default.
Set `SYSMON_ALLOWED_HOSTS=localhost` on the service to turn the check on (see [Security](security.md)), or use a token.

(Tested on the VM with socat 1.8.1.3, run as the agent user, with Claude Code connected through it.) Test the
socket directly with `curl --unix-socket /run/sysmon/sysmon.sock http://localhost/mcp ...`.

For Claude Code add `--scope user` to have the server in all projects.

### Why hooks and guidance

The README has a short [guidance text](../README.md#tell-the-agent-when-to-ask) for `AGENTS.md` or `CLAUDE.md`. The tool it names is `health`
on the server `sysmon`. The server sends the same advice in its `instructions` field.
None of Claude Code, Copilot CLI and Codex CLI opens a push stream (see [below](#observed-client-behavior)), so the primary channel
is the [client hooks](hooks.md#client-hooks---hook) on Claude Code and Copilot CLI, which put the status into the agent's context
(and deny heavy commands at `critical`) without the agent asking. Keep this guidance anyway: it covers clients without
hooks (Codex CLI), machines where the hooks are not installed, and the moments between two hook runs.

## Observed client behavior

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
[client hooks](hooks.md#client-hooks---hook) are therefore the main delivery channel, with the [agent guidance](../README.md#tell-the-agent-when-to-ask) as the
fallback.

### What reaches the model

Measured on 2026-12-26 with v0.10.0. For Copilot CLI and Codex CLI a local stand-in for the model API recorded the request
body of a `copilot -p` and a `codex exec` run; the Claude Code row was measured for #100, before the release:

| Client | sysmon tools in the first request | Output schemas |
|---|---|---|
| Claude Code 2.1.358 | loaded on demand (tool search) | not sent |
| Copilot CLI 1.0.129, custom model provider (`completions` and `responses` API) | all 12: name, description, input schema | not sent |
| Codex CLI 0.174.0 (`responses` API) | all 12: name, description, input schema | not sent |

So the output schemas (about 5500 tokens) take no context in these clients. Copilot CLI and Codex CLI send the whole tool
list, so there `SYSMON_TOOLS` saves context directly. Copilot CLI with GitHub's own model routing was not recorded.

To repeat it, use a local endpoint, an empty `COPILOT_HOME` or `CODEX_HOME` and no tokens in the environment: for Copilot CLI
`COPILOT_OFFLINE=true`, `COPILOT_PROVIDER_BASE_URL` and `COPILOT_MODEL`, for Codex CLI `-c model_provider=...` with
`-c 'model_providers.<name>={...}'`. Save only the request body, not the headers.

### Client hooks, measured live

#### v0.12.0: real memory pressure without earlyoom and swap

Run on 2026-12-29 on an x64 Kairos host with 4 CPUs, 8 GB RAM, **no swap and no earlyoom**, with the released bundle:
`tests/pressure.sh --hooks --containers 9 --mb 900 --duration 100`. Agents of Claude Code, Codex CLI and Copilot CLI were running. The test calls the
hooks itself, with the installed settings; a live session did not take part.

| Check | Result |
|---|---|
| Heavy commands at `critical` | the hook refused all 22 |
| Processes that were killed | 12, all by the kernel. Each was explained once to both clients |
| Service | not restarted, `health` answered every sample |
| Slowest hook | **11.5 s**. 3 of 124 calls took longer than 5 s; half of them took up to 84 ms |

The three slow calls were two pre hooks (11.5 s and 7.6 s) and one post hook (10.9 s). The installed files made the clients wait only 5 s,
so in a live session the two refusals would have come too late, and the commands would have run. That is why they now wait 15 s. Tried with a
hook that refuses a command after 8 s, with Claude Code 2.1.335 and Copilot CLI 1.0.129 and a local stand-in for the model API:

| Timeout in the hook file | Both clients |
|---|---|
| 5 s | stop the hook and run the command |
| 15 s | wait, and refuse the command |

The whole machine stood still then: the test asks for `health` every second, and once two answers were 23 s apart. Without swap and
earlyoom the kernel first drops the programs from memory and reads them from the disk again, and it kills late. The first `critical` came
11 s before the first kill, with 9 % of the RAM available; the lowest value was 1.3 %. Five of the first six victims were agents and their
helpers, not the containers that filled the memory. So on a machine without swap, earlyoom matters even more.

Not comparable with the runs of v0.3.0 to v0.3.3 below, which had swap and earlyoom. A run with both is still to be done (#171).

#### v0.11.5: forced states

Runs on 2026-12-28 with Claude Code 2.1.335 (`claude -p`) and Copilot CLI 1.0.129 (`copilot -p`) on an 8 GB x64 Kairos host with
the released bundle. The clients talked to private servers with forced thresholds and to a local stand-in for the model API, which
asked for the commands one after another. Both clients behaved the same:

| Step | Result |
|---|---|
| Commands at `ok`, or with the server stopped | no text, they run |
| First shell command at `warn` | context text (Claude Code before the command, Copilot CLI after it) |
| Next commands, nothing changed | silent |
| `docker run --rm hello-world` at `critical` | refused with the reason |
| `docker compose up -V`, `dotnet test --help`, `yarn test --help` at `critical` (#160) | refused with the reason |
| `docker run --help`, `docker ps` at `critical` | run, with the context text once |

The installed policy hook took part as well: four Copilot sessions started at once took about 19 points of free RAM in 10 s, the
installed service went to `warn` for 13 s because of the fast drop, and the sessions got its text.

Not covered: interactive sessions, commands in a subagent, real memory pressure, and how a real model reacts to a refusal.

#### v0.10.0: forced states

Runs on 2026-12-26 with Claude Code 2.1.335 (`claude -p`) and Copilot CLI 1.0.129 (`copilot -p`) on an 8 GB host without
swap, against private servers with forced thresholds. Both clients behaved the same:

| Step | Result |
|---|---|
| First shell command at `warn` (disk) | context text |
| Next command, nothing changed | silent |
| RAM problem joins, status still `warn` | context text once, then silent |
| Shell command in a subagent | context text once, in the subagent's own context |
| `docker run` at `critical` | refused with the reason |
| `docker ps` at `critical` | runs, with the context text |

Not covered: real memory pressure with this version, and interactive sessions.

#### v0.3.0 to v0.3.3: forced states and real memory pressure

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
