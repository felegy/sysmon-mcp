# sysmon-mcp

[![CI](https://github.com/felegy/sysmon-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/felegy/sysmon-mcp/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/felegy/sysmon-mcp)](https://github.com/felegy/sysmon-mcp/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

**Keeps AI coding agents from running a Linux machine out of memory.** Agents start containers, builds and tests in parallel
without seeing the load, until an OOM killer ends their work without a word. sysmon-mcp watches the host and tells them in
time.

- **Warns** the agent when memory, IO or disk gets short
- **Refuses** new heavy commands while the state is critical; looking at and stopping containers stays possible
- **Explains** an OOM kill: what was killed, in which container and why

It works with Claude Code, GitHub Copilot CLI and Codex CLI. It is one small binary (4.6 MiB, about 7 MB of memory, no
runtime needed), only reads, and runs as a hardened systemd service.

<!-- DEMO: record it, upload it, then replace ID and remove these comment marks.
[![asciicast](https://asciinema.org/a/ID.svg)](https://asciinema.org/a/ID)
-->

What the agent gets when it runs `docker run` on a machine that is almost full:

```text
sysmon: host health is critical, so this heavy command is refused: RAM available 8.1% (< 10%);
reduce parallel containers/jobs. Stop starting new work; wait until health is ok.
```

**Contents:** [Install](#install) · [Configure](#configure) · [Connect your agent](#connect-your-agent) ·
[Environment variables](#environment-variables) · [Hooks](#hooks) · [User slices](#user-slices) ·
[More documentation](#more-documentation) · [Development](#development)

## Install

You need Linux with systemd, on x64 or arm64. [earlyoom](https://github.com/rfjakob/earlyoom) is optional.

### By hand

```bash
VERSION=0.10.0   # see the Releases page
ARCH=x64         # or arm64
NAME=sysmon-mcp-$VERSION-linux-$ARCH
URL=https://github.com/felegy/sysmon-mcp/releases/download/v$VERSION

curl -fLO "$URL/$NAME.tar.gz" -O "$URL/SHA256SUMS"
sha256sum -c --ignore-missing SHA256SUMS
tar xzf "$NAME.tar.gz" && cd "$NAME"

sudo install -D -m 0755 sysmon-mcp /opt/sysmon/sysmon-mcp
sudo ln -sfn /opt/sysmon/sysmon-mcp /usr/local/bin/sysmon-mcp   # the hooks use this path
sudo install -m 0644 deploy/systemd/sysmon-mcp.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now sysmon-mcp
```

Check it with `systemctl status sysmon-mcp` and `sysmon-mcp --check`, which prints the current state. The service listens on
`http://127.0.0.1:8765/mcp`, on this machine only. Container image, Unix socket and token:
[deployment guide](docs/deployment.md).

### On Kairos, with the bundle

```bash
sudo kairos-agent install-bundle run://ghcr.io/felegy/sysmon-mcp-bundle:0.10.0
sudo reboot
```

Or in the cloud-config, for a new node:

```yaml
bundles:
  - targets:
      - run://ghcr.io/felegy/sysmon-mcp-bundle:0.10.0
```

The service starts at the next boot. Offline install, update and removal: [bundle guide](deploy/kairos-bundle/README.md).

## Configure

The defaults suit most machines. Settings are [environment variables](#environment-variables) of the service:

| Installed | Where the settings go |
|---|---|
| By hand | `sudo systemctl edit sysmon-mcp`, then `[Service]` and one `Environment=NAME=value` line each |
| Kairos | `/usr/local/etc/sysmon-mcp.env` (`root:root`, 0600), one `NAME=value` line each; [example](deploy/kairos-bundle/sysmon-mcp.env.example) |

Then run `sudo systemctl restart sysmon-mcp`. Keep a token out of the unit, see [Token](docs/deployment.md#deployment-systemd).

These states come out of the measurements:

| Status | When (defaults) |
|---|---|
| `warn` | RAM below 20% or falling fast, swap below 15%, memory or IO stalls, a disk below 10%, a watched slice near its limit |
| `critical` | RAM below 10%, heavy memory stalls, a disk below 5%, a watched slice at its limit or stalled |

A worse state applies at once, a better one after 5 calmer samples. All rules and thresholds: [health guide](docs/health.md).

## Connect your agent

There are two ways, and they work well together:

- **[Hooks](#hooks)** (Claude Code, Copilot CLI): warnings, refusals and kill explanations arrive by themselves. While the
  state is `ok` they cost no context.
- **MCP tools** (every client): the agent can also ask, for example which container uses the memory.

```bash
# Claude Code, for all your projects
claude mcp add --scope user --transport http sysmon http://127.0.0.1:8765/mcp

# GitHub Copilot CLI
copilot mcp add --transport http sysmon http://127.0.0.1:8765/mcp

# Codex CLI
codex mcp add sysmon --url http://127.0.0.1:8765/mcp
```

With a token, over stdio or through a Unix socket: [client guide](docs/clients.md#client-setup).

| Tool | Answers |
|---|---|
| `health` | Can I start heavy work now, and if not, why? |
| `containers`, `top_memory_processes` | What uses the machine? |
| `earlyoom` | Why did my process die? |
| `events`, `peaks` | What happened while I was not looking? |
| `memory`, `pressure`, `zram`, `load`, `disk` | Single figures |
| `describe` | What do the fields of another tool mean? |

Results are short by default; `detail: true` returns every field of `health`, `containers` and `events`. More:
[tools guide](docs/tools.md).

### Agent guidance

For clients without hooks, add this to `AGENTS.md` or `CLAUDE.md`:

> Before starting heavy parallel work (many containers, parallel builds/tests), call `sysmon.health`. If the status is `warn`, reduce parallelism; if `critical`, stop starting new work and wait until it is `ok`.

## Environment variables

The ones you are most likely to need:

| Variable | Default | Meaning |
|---|---|---|
| `SYSMON_THRESHOLDS` | built-in | Limits for `warn` and `critical`, for example `ram_warn=25,ram_crit=12` ([list](docs/health.md#threshold-tuning)) |
| `SYSMON_WATCH_CGROUPS` | none | Slices to watch next to the host, for example `user-1001.slice` ([below](#user-slices)) |
| `SYSMON_TOOLS` | all | Tools to offer, for example `health,containers,earlyoom`. Saves context in clients that load every tool, such as Copilot CLI |
| `SYSMON_DISK_EXCLUDE` | `/oem,/boot/efi,/boot/efi/*` | Mount points that do not count |
| `SYSMON_LISTEN` | in the unit: `tcp://127.0.0.1:8765` | Address, or a Unix socket such as `unix:///run/sysmon/sysmon.sock` |
| `SYSMON_TOKEN` | none | Bearer token that every request must send |

All variables, the command line, exit codes and logs: [configuration reference](docs/configuration.md).

## Hooks

A hook asks the service before and after the agent's tool calls. If the service does not answer, the hook lets the command
through.

**By hand**, from the unpacked release:

```bash
sudo install -D -m 0644 deploy/hooks/claude-managed-settings.json /etc/claude-code/managed-settings.d/50-sysmon-mcp.json
sudo install -D -m 0644 deploy/hooks/copilot-policy.json /etc/github-copilot/policy.d/sysmon-mcp.json
```

**On Kairos**, add `SYSMON_HOOKS=1` to `/usr/local/etc/sysmon-mcp.env` and reboot.

Both files apply to every user of the machine, and an agent without root rights (membership in the `docker` group counts as root) cannot turn them off. If the service has a
token, the hooks need it too: [token for the hooks](docs/hooks.md#installing-the-hooks).

| Variable of the hook | Default | Meaning |
|---|---|---|
| `SYSMON_HOOK_HEAVY` | built-in | Regex of the commands to refuse at `critical` |
| `SYSMON_HOOK_REPEAT_S` | no repeat | Repeats an unchanged warning after this many seconds |

They belong to the hook command, not to the service. What exactly is refused, and the other variables:
[hooks guide](docs/hooks.md).

## User slices

If an agent and its rootless containers run inside their own slice (`user-1001.slice`) with a `MemoryMax`, the kernel kills
there while the host still has plenty of memory. Let the service watch that limit too:

```
SYSMON_WATCH_CGROUPS=user-1001.slice
```

The slice then raises `warn` at 90% and `critical` at 95% of its limit, and the hooks act on it like on the host's state.

Set only `MemoryMax` and leave `MemoryHigh=infinity`. With both close together the kernel can throttle everything in the slice
for a long time without killing anything. Details: [watching the agent slice](docs/health.md#watching-the-agent-slice).

## More documentation

| Guide | Content |
|---|---|
| [Deployment](docs/deployment.md) | systemd unit, Unix socket, token, container image, Kairos, protecting agents from earlyoom |
| [Configuration](docs/configuration.md) | Command line, exit codes, every variable, logs |
| [Clients](docs/clients.md) | Setup variants, how each client really behaves |
| [Hooks](docs/hooks.md) | What is refused, kill explanations, installation |
| [Health](docs/health.md) | Rules, thresholds, slices, disks |
| [Tools](docs/tools.md) | Every tool and field, event history |
| [Testing with curl](docs/curl-testing.md) | Calling the service without a client |
| [Security](docs/security.md) | What it can and cannot do, limits, checks |
| [Protocol](docs/protocol.md) | MCP versions, push, deviations from the specification |
| [Development](docs/development.md) | Build, tests, source layout, background |

## Development

The server is C# on .NET 10, compiled with Native AOT. You need the SDK from [`global.json`](global.json), `clang` and
`zlib1g-dev`.

```bash
dotnet test                                                         # unit tests
dotnet publish src/SysMon/SysMon.csproj -c Release -r linux-x64     # the binary
bash tests/integration.sh                                           # tests against that binary (needs curl, jq)
```

Changes start with an issue and go into `main` through a pull request; CI must pass on x64 and arm64. A `v*` tag builds the
release with the binaries, the container image and the Kairos bundle. More: [development guide](docs/development.md).

Licensed under [MIT](LICENSE).
