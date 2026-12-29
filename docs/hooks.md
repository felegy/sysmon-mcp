# Client hooks

How a health warning reaches Claude Code and Copilot CLI. Overview: [README](../README.md#client-hooks).

## Client hooks (`--hook`)

`sysmon-mcp --hook <claude|copilot> <pre-tool-use|post-tool-use> [--config FILE]` is a one-shot for a client's tool-call hooks. It reads
the hook JSON on stdin, asks the **running service** (`SYSMON_LISTEN`, default `tcp://127.0.0.1:8765`; `SYSMON_TOKEN`, or
the file named by `SYSMON_TOKEN_FILE`) for `health` (and, after a tool, sometimes `earlyoom`), and prints one JSON object
or nothing.

- `ok`: no output. `warn`: a short context text (Claude before the tool, Copilot after it), said once until the status changes
  or a new kind of problem joins it (memory, IO, disk, CPU, watched cgroup), because it stays in the agent's context; `SYSMON_HOOK_REPEAT_S` turns on reminders. Only tools that can start work get it: the
  shell and subagents (`Bash`, `Agent`, `Task`; `bash`, `shell`, `task` for Copilot).
- The state behind "repeated" and "not reported yet" is one small file per client **session** under
  `$XDG_RUNTIME_DIR/sysmon-hook/` (the hashed `session_id` of Claude Code, `sessionId` of Copilot CLI if it sends one), so
  parallel sessions each get the warning and the kill explanation. A subagent of Claude Code (`agent_id`) has its own context and so
  its own file. Without a session id the runs of a client share one file.
  Files untouched for 2 days are removed.
  If the runtime directory is missing or read-only, as in some agent sandboxes, the files go to `/tmp/sysmon-hook-<uid>/`. A
  sandbox must keep one of the two writable and the same between hook calls. Otherwise the hook cannot remember what it said:
  it repeats an unchanged warning before every command, and a kill explanation after every tool call for 2 minutes. Refusals
  at `critical` do not need the state.
- `critical`: a shell command that **starts** something heavy is denied with the reasons (and, if only a disk is the cause, the advice to free space instead of to wait); any other shell command gets the
  context text. The default covers `make`, `ninja`, `cmake --build`, `ctest`, `cargo`, `go build/test/run/install`,
  `dotnet build/test/publish/run/restore/pack`, `npm`/`bun ci/install/test/run/start/update` (also `i`, `t` and the like), `pnpm`, `yarn`,
  `pytest`, `python -m unittest`, `tox`, `jest`, `vitest`, `playwright test`, `mvn`, `gradle` (also `./mvnw`, `./gradlew`), also behind
  `uv run`, `poetry run`, `uvx`, `npx`, `npm exec`, `python -m` and the like. Options may come before the subcommand (`npm --prefix web ci`).
  - **Cleaning, listing, explaining:** these pass, because a full disk needs them: `make`, `ninja`, `mvn` and `gradle` when every goal is
    `clean` (also `distclean` and the like) or `help`, dry runs (`make -n`, `ninja -n`), `cmake --build x --target clean`, `gradle --stop`,
    `cargo clean/fmt/tree/metadata/...`, `cargo --list`, `pnpm store prune`, `pnpm`/`yarn list/why/outdated/...`, `yarn cache clean`, and
    any of the commands with only `--help` after the subcommand (`docker run --help`). `make clean all` is denied. So is a script of
    `pnpm`, `yarn` or `bun` with `--help` (`yarn test --help`), because it starts and gets the flag itself, and
    `dotnet test --help`, because it can build the tests first to ask them for their options.
  - **Containers:** of `docker`, `podman`, `nerdctl`, `buildah` and `compose` only the subcommands that start, build or fetch
    something are denied (`run`, `build`, `create`, `start`, `restart`, `exec`, `pull`, `compose up`, `service create`, ...). `ps`, `logs`,
    `stats`, `stop`, `kill`, `rm`, `prune` and `compose down` always pass: at `critical` they are how an agent finds and stops
    what fills the memory or the disk.
  - **Command position:** the command line is cut into its simple commands at `;`, `&&`, `||`, `|`, `&`, newlines, `(`, `$(`
    and backticks (text inside quotes does not split and is never a command), leading `VAR=value` assignments and wrappers
    (`sudo` with its options, `env`, `time`, `nice`, `ionice`, `timeout <duration>`, `nohup`, `setsid`, `stdbuf`, `exec`, `command`, `xargs` with
    options) are skipped, and the default pattern must match at the start of what is left. So `cd x && docker build .`,
    `sudo -E docker run x`, `FOO=1 make -j8`, `ls | xargs docker start` and `echo $(docker run x)` (a command substitution is a
    command) are denied; `echo docker is great`, `git commit -m "make it work"` and `grep -r "npm install" .` are not.
  - **Here-documents:** the body is data, so a commit message or a file written with `<<'EOF'` may hold any line. Two parts of
    it still count: command substitutions in an unquoted body, and the whole body when a shell reads it (`bash <<EOF`,
    `cat <<EOF | bash`).
  - A line continued with `\`, a substitution in an argument (`-f "$(pwd)/a.yml"`) and a quoted option value with spaces do not
    hide the subcommand that follows.
  - `command -v docker` and a program with only `--version` or `--help` are lookups and pass. `-V` counts as a lookup only for `cargo` and
    `pytest`: `ctest -V` and `docker compose up -V` start work. `bash -c '...'` is looked into. It is a
    heuristic lexer, not a shell: it never throws and only the first 8 KiB are examined.
  - Judging a command normally takes less than 1 ms. A hook that is itself short of memory is much slower, because its pages are read
    from the disk again while it runs, so the limit is 1 s; after that the command passes. With the 50 ms of 0.11.5, a hook that had
    only 8.25 MiB let `npm test` pass at `critical` in 103 of 360 calls (slow test disk).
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

### Settings

The installed hooks run with `--config /etc/sysmon-mcp-hook.env`. The settings then come **only from that file**, never from the
environment, because a project can set the environment of the client (`env` in `.claude/settings.json`) and could otherwise
redirect the hook to another server or turn its refusals off.

- The file holds `NAME=value` lines and `#` comments. Without the file the defaults apply.
- It must belong to root and be writable only by root, or the hook refuses it (and fails open). Keep the token out of it: it
  names the token file in `SYSMON_TOKEN_FILE`.
- In an agent sandbox with its own user namespace that has no uid 0 (bubblewrap maps only the agent's uid), the kernel shows
  root's files as the overflow uid (`/proc/sys/kernel/overflowuid`, normally 65534, "nobody"). There the hook accepts that
  owner instead of root, but only when no id of the namespace is the overflow uid, so a file of the agent can never pass. Seen
  from such a sandbox, the files of other users of the host look the same, so keep the `--config` path in a directory only root
  can write (`/etc`).
- Without `--config` (a hook of your own) the variables come from the environment. Then `SYSMON_LISTEN` must be a loopback
  address or a Unix socket.
- Over loopback TCP the hook talks only to a listener of root, a system user, a systemd dynamic user or its own user. If another
  ordinary user runs your service, use the Unix socket variant.

This guards against a careless or malicious project, not against everything that controls the client: the hook runs as the agent
user, in an environment that user can change.

| Hook variable | Default | Meaning |
|---|---|---|
| `SYSMON_HOOK_TIMEOUT_MS` | `1000` | Deadline of the `health` call (connect, send and receive together). Normal calls take about 10 ms; the default only matters when the service is slow, as it can be under heavy memory pressure (it exceeded the earlier 300 ms in 3 of about 30 samples at `critical`). |
| `SYSMON_HOOK_EARLYOOM_TIMEOUT_MS` | `2000` | Separate deadline of the `earlyoom` call (journal lookup). |
| `SYSMON_HOOK_REPEAT_S` | unset: no repeat | Repeats the text of an unchanged status after this many seconds, for example in very long sessions whose context gets summarized; `0` repeats every time. |
| `SYSMON_HOOK_HEAVY` | built-in regex | Which shell commands a `critical` status denies. A custom pattern is applied **unanchored to each simple command** (after the segment split and with assignments and wrappers stripped, see above), not to the whole line and not only at its start: anchor it with `^` if it must match the program name (`^(docker|zip)\b`). A pattern that does not compile falls back to the default. |
| `SYSMON_LISTEN` | `tcp://127.0.0.1:8765` | Address of the service. |
| `SYSMON_TOKEN_FILE` | unset | File holding the bearer token (at most 4 KiB). |

The Copilot payload shape (`toolName`, `toolArgs` as an object or a JSON string) is taken from the documentation. It was
not captured directly, but a live `copilot -p` shell call was denied by the installed policy hook (see
[Client hooks, measured live](clients.md#client-hooks-measured-live)).

The hooks are the main way a health warning reaches an agent, because no tested client opens a push stream (see
[Observed client behavior](clients.md#observed-client-behavior)). The push path stays for clients that do subscribe.

## Installing the hooks

Two ready-made configs are in [`deploy/hooks/`](../deploy/hooks). They run `/usr/local/bin/sysmon-mcp --hook ...` with a
client-side timeout of 15 s as a backstop. The hook's own deadlines are 1 s for `health`, 2 s for `earlyoom` and 1 s for its input, so it normally
ends long before; it always exits 0. But on a machine that stands still for lack of memory a hook took up to 11.5 s
([measured](clients.md#client-hooks-measured-live)), and a client that stops waiting runs the command. Install them as the
machine-wide, agent-proof locations of the clients:

```bash
sudo install -D -m 0644 -o root -g root deploy/hooks/claude-managed-settings.json /etc/claude-code/managed-settings.d/50-sysmon-mcp.json
sudo install -D -m 0644 -o root -g root deploy/hooks/copilot-policy.json /etc/github-copilot/policy.d/sysmon-mcp.json
```

- **Claude Code** reads managed settings from `/etc/claude-code/managed-settings.json` and the drop-ins in
  `/etc/claude-code/managed-settings.d/*.json` (merged alphabetically); a user's `disableAllHooks` cannot switch managed
  hooks off. The config hooks `PreToolUse`, `PostToolUse` and `PostToolUseFailure` for every tool (`matcher` `*`).
- **Copilot CLI** loads policy hooks from `/etc/github-copilot/policy.d/*.json`; each file must be owned by root and not be
  group- or world-writable. A user cannot disable them. The config hooks `preToolUse` and `postToolUse`.
- The binary must be at `/usr/local/bin/sysmon-mcp`; change the path in both files otherwise. The files install the hooks
  for every user of the machine.

**Token.** The files are world-readable, so they never contain a token. If the service has a token, put the same token
alone into a file the agent user can read but not change, and name it in the settings file:

```bash
sudo install -m 0640 -o root -g <agent group> /dev/stdin /usr/local/etc/sysmon-mcp-hook.token   # paste the token, then Ctrl-D
echo 'SYSMON_TOKEN_FILE=/usr/local/etc/sysmon-mcp-hook.token' | sudo tee /etc/sysmon-mcp-hook.env >/dev/null
```

Name the file only if it exists: a `SYSMON_TOKEN_FILE` that cannot be read makes the hook fail (fail open: no context, exit
0). If the service listens elsewhere than `tcp://127.0.0.1:8765`, add a `SYSMON_LISTEN=` line. The service itself never reads
this file. On Kairos the bundle does all of this at boot, opt-in: see [Kairos](deployment.md#kairos-immutable-os).

**Upgrading from 0.12.0 or earlier.** Install both config files again to get the timeout of 15 s; the old ones still work, with 5 s. On Kairos
the bundle does it.

**Upgrading from 0.10.0 or earlier.** Install the new binary first, then both config files again: the old ones have no `--config` and
read the environment. Settings you had put into the commands or the `env` field go into `/etc/sysmon-mcp-hook.env`.
