<div align="center">

# sysmon-mcp

**Let your AI coding agents see the machine before it kills their work.**

**[Install](#install)** · **[Configure](#configure)** · **[Use](#use)** · **[Tools](#tools)** · **[Development](#development)** ·
**[Documentation](docs/README.md)**

[![CI](https://github.com/felegy/sysmon-mcp/actions/workflows/ci.yml/badge.svg?branch=main&event=push)](https://github.com/felegy/sysmon-mcp/actions/workflows/ci.yml)
[![Release](docs/badges/release.svg)](https://github.com/felegy/sysmon-mcp/releases)
[![License: MIT](docs/badges/license.svg)](LICENSE)

---

<!-- DEMO: after recording, replace CAST_ID and remove these comment marks.
[![asciicast](https://asciinema.org/a/CAST_ID.svg)](https://asciinema.org/a/CAST_ID)
-->

</div>

`sysmon-mcp` is a small, **read-only MCP server** that reports Linux system health to AI coding agents.

**The problem.** Agents start containers, builds and test suites in parallel, but they cannot see how much memory is left. When
it runs out, [earlyoom](https://github.com/rfjakob/earlyoom) or the kernel OOM killer ends their processes without warning.

**The solution.** `sysmon-mcp` watches memory, swap, pressure (PSI), disks and containers. Agents ask it through MCP, and client
hooks bring warnings to them even when they do not ask.

```mermaid
flowchart LR
  K["/proc, /sys, journal"] --> S["sysmon-mcp service"]
  S -->|MCP tools| A["Claude Code, Copilot CLI, Codex CLI"]
  S -->|health| H["client hooks"]
  H -->|"warn, deny, explain a kill"| A
```
[![Architecture diagram of felegy/sysmon-mcp](https://gitdiagram.com/felegy/sysmon-mcp/diagram.png)](https://gitdiagram.com/felegy/sysmon-mcp?utm_source=readme&utm_medium=picture)

| Status | When (defaults) | What the agent should do |
|---|---|---|
| `ok` | | Carry on |
| `warn` | RAM below 20% or falling fast, swap below 15% while RAM is below 40%, memory or IO stalls, a disk below 10% | Reduce parallelism |
| `critical` | RAM below 10%, heavy memory stalls, a disk that work depends on below 5% and 5 GiB | Start no new heavy work. Hooks deny heavy shell commands |

What an agent gets for `docker run` on a machine that is almost full:

```text
sysmon: host health is critical, so this heavy command is refused: RAM available 8.1% (< 10%);
reduce parallel containers/jobs. Stop starting new work; wait until health is ok.
```

## Install

| Artifact | Where | Best for |
|---|---|---|
| Tarball (`linux-x64`, `linux-arm64`) | [GitHub Releases](https://github.com/felegy/sysmon-mcp/releases) | VMs and workstations with systemd |
| Kairos bundle | `ghcr.io/felegy/sysmon-mcp-bundle` | Immutable [Kairos](https://kairos.io) nodes |
| OCI image | `ghcr.io/felegy/sysmon-mcp` | Containers, stdio use |

The server is a single .NET Native AOT binary (5.2 MiB, about 15 MiB of memory). It needs no .NET runtime.

### Requirements

| Needed | Which |
|---|---|
| Linux | x64 or arm64 |
| C library | glibc 2.34 or newer: Ubuntu 22.04, Debian 12, RHEL 9, Amazon Linux 2023. Not Alpine (musl). The OCI image brings its own |
| Kernel | Pressure data (PSI) and cgroup v2 for all checks. RHEL 8 and newer need the kernel parameter `psi=1` |
| systemd | For the service and for the details of a kill, which come from its journal |

What is missing without each of them: [deployment guide](docs/deployment.md#requirements).

### By hand, as a systemd service

Download and check the tarball:

```bash
VERSION=0.12.1 ARCH=x64   # or arm64
NAME=sysmon-mcp-$VERSION-linux-$ARCH
BASE=https://github.com/felegy/sysmon-mcp/releases/download/v$VERSION
curl -fLO $BASE/$NAME.tar.gz
curl -fLO $BASE/SHA256SUMS
sha256sum -c --ignore-missing SHA256SUMS
gh attestation verify $NAME.tar.gz --repo felegy/sysmon-mcp   # optional: provenance
tar -xzf $NAME.tar.gz
cd $NAME
```

Install and start it:

```bash
sudo install -m 0755 -o root -g root sysmon-mcp /usr/local/bin/sysmon-mcp
sed 's#/opt/sysmon/sysmon-mcp#/usr/local/bin/sysmon-mcp#' deploy/systemd/sysmon-mcp.service \
  | sudo tee /etc/systemd/system/sysmon-mcp.service >/dev/null
sudo systemctl daemon-reload
sudo systemctl enable --now sysmon-mcp

systemctl status sysmon-mcp
sysmon-mcp --check   # prints one health report; exit code 1 on critical
```

The service listens on `http://127.0.0.1:8765/mcp`, on this machine only. The unit is hardened and runs as a dynamic,
unprivileged user. More: [deployment guide](docs/deployment.md).

### On Kairos, with the bundle

On Kairos `/usr` is read-only and most of `/etc` is rebuilt at boot. The bundle puts the binary and a boot step into
`/usr/local`, which writes and starts the service at every boot:

```bash
sudo kairos-agent install-bundle run://ghcr.io/felegy/sysmon-mcp-bundle:0.12.1
sudo reboot
```

Or in the cloud-config, when provisioning a node:

```yaml
bundles:
  - targets:
      - run://ghcr.io/felegy/sysmon-mcp-bundle:0.12.1
```

Offline install, update and removal: [Kairos bundle guide](deploy/kairos-bundle/README.md).

### As a container

```bash
docker run -i --rm ghcr.io/felegy/sysmon-mcp:0.12.1                       # stdio
docker run --rm -e SYSMON_LISTEN=tcp://0.0.0.0:8765 \
  -p 127.0.0.1:8765:8765 ghcr.io/felegy/sysmon-mcp:0.12.1                 # HTTP, loopback only
```

> In a container, host memory and PSI are correct, but the rest of the host is hidden: its processes, other containers
> (`containers` returns an empty list), its disks and the earlyoom journal. For all features, run the systemd service.

---

## Configure

The defaults suit most machines. Settings are environment variables of the service:

| Installed | Where the settings go |
|---|---|
| By hand | `sudo systemctl edit sysmon-mcp`, then `[Service]` and one `Environment=NAME=value` line each |
| Kairos | `/usr/local/etc/sysmon-mcp.env` (`root:root`, `0600`), one `NAME=value` line each |

Then run `sudo systemctl restart sysmon-mcp`.

### Environment variables

| Variable | Default | Meaning |
|---|---|---|
| `SYSMON_THRESHOLDS` | built-in | Limits for `warn` and `critical`, for example `ram_warn=25,ram_crit=12` ([list](docs/health.md#threshold-tuning)) |
| `SYSMON_WATCH_CGROUPS` | none | Slices to watch next to the host ([below](#watch-an-agent-slice)) |
| `SYSMON_TOOLS` | all | Tools to offer, for example `health,containers,earlyoom`. Saves context in clients that load every tool, such as Copilot CLI |
| `SYSMON_DISK_EXCLUDE` | `/oem,/boot,/boot/efi,/boot/efi/*` | Mount points that do not count |
| `SYSMON_DISK_CRITICAL` | system, `/home` and container disks | Mount points whose disk can be `critical`; add yours if agents work on a disk such as `/data` ([list](docs/health.md#disks-that-can-be-critical)) |
| `SYSMON_LISTEN` | in the unit: `tcp://127.0.0.1:8765` | Address and port, for example `tcp://127.0.0.1:9000`. Hooks installed by hand need the same value ([how](docs/hooks.md#installing-the-hooks)). A Unix socket also needs [changes to the unit](docs/deployment.md#deployment-systemd) |
| `SYSMON_TOKEN` | none | Bearer token that every request must send. Keep it in a root-only file, see [Token](docs/deployment.md#deployment-systemd) |

All variables, the command line, exit codes and logs: [configuration reference](docs/configuration.md).

---

## Use

### Connect your agent

```bash
claude  mcp add --scope user --transport http sysmon http://127.0.0.1:8765/mcp   # user: all your projects
copilot mcp add --transport http sysmon http://127.0.0.1:8765/mcp
codex   mcp add sysmon --url http://127.0.0.1:8765/mcp
```

Without a service (stdio, the history covers only that session):

```bash
claude mcp add sysmon -- /usr/local/bin/sysmon-mcp
```

With a token, or through a Unix socket: [client guide](docs/clients.md#client-setup).

### Tell the agent when to ask

Add to `AGENTS.md` or `CLAUDE.md`:

```markdown
Call the `sysmon` `health` tool before heavy work (builds, tests, containers).
If `warn`, reduce parallelism. If `critical`, start no new heavy work and wait for `ok`.
After an unexpected exit (e.g. 137), check the `earlyoom` and `events` tools before retrying.
```

### Client hooks

With hooks, **Claude Code** and **Copilot CLI** get the status without asking:

- `ok`: nothing, so no context is used
- `warn`: a short text, once, until the status changes or a new kind of problem joins it
- `critical`: heavy commands (`docker run`, `make`, `npm test`, ...) are denied; looking at and stopping containers stays possible
- after an OOM kill: what was killed, in which container and why

They fail open: if the service is unreachable, nothing is blocked. **By hand**, inside the extracted tarball:

```bash
sudo install -D -m 0644 -o root -g root deploy/hooks/claude-managed-settings.json \
  /etc/claude-code/managed-settings.d/50-sysmon-mcp.json
sudo install -D -m 0644 -o root -g root deploy/hooks/copilot-policy.json \
  /etc/github-copilot/policy.d/sysmon-mcp.json
```

**On Kairos**, add `SYSMON_HOOKS=1` to `/usr/local/etc/sysmon-mcp.env` and reboot.

The files apply to every user of the machine. If the service has a token or a non-default address, the hooks need it too; without
it they silently do nothing. Token setup, the exact rules and
the variables of the hooks: [hooks guide](docs/hooks.md).

### Watch an agent slice

If agents and their rootless containers run under a capped user slice, the host can look healthy while the slice is out of memory.
Cap the slice:

```ini
# /etc/systemd/system/user-1001.slice.d/50-limits.conf
[Slice]
MemoryMax=6G
MemoryHigh=infinity
MemorySwapMax=2500M
```

and let the service watch it:

```ini
# sudo systemctl edit sysmon-mcp
[Service]
Environment=SYSMON_WATCH_CGROUPS=user-1001.slice
```

```bash
sudo systemctl daemon-reload && sudo systemctl restart sysmon-mcp
```

The slice then raises `warn` at 90% and `critical` at 95% of its limit, and the hooks act on it like on the host's state.

> ⚠️ Do not set `MemoryHigh` close to `MemoryMax`: the slice can stall for a long time without any OOM kill. Details:
> [watching the agent slice](docs/health.md#watching-the-agent-slice).

### Try it with curl

```bash
curl -s http://127.0.0.1:8765/mcp \
  -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"health","arguments":{}}}' \
  | jq -r '.result.content[0].text' | jq '{status, reasons}'
```

With a token, add `-H "Authorization: Bearer $TOKEN"`. All tools and common errors: [curl testing guide](docs/curl-testing.md).

---

## Tools

All tools are read-only.

| Tool | Arguments | What it tells you |
|---|---|---|
| `health` | `detail` | Overall status and the reasons for it. **Call this first** |
| `containers` | `limit`, `sort`, `detail` | Memory, CPU, IO, limits and OOM counts per container (cgroup v2, no Docker socket) |
| `top_memory_processes` | `limit` | Largest processes with their cgroup and container id |
| `earlyoom` | | earlyoom state and recent kills by earlyoom or the kernel: who was killed and why |
| `events` | `window_s`, `kind`, `limit`, `detail` | Status changes, kills and service starts of the last 48 hours |
| `peaks` | `window_s` | Worst values over up to one hour |
| `memory`, `pressure`, `zram`, `load` | | RAM and swap, PSI, compressed swap, load averages |
| `disk` | | Free space and inodes of writable filesystems |
| `describe` | `tool` | The full explanation of another tool and its fields |

Results are short by default to save context; `detail: true` returns every field. The health report is also available as the resource
`sysmon://health`. Full field list: [tools guide](docs/tools.md). Rules and thresholds: [health guide](docs/health.md). What stays the
same in later versions: [compatibility](docs/compatibility.md).

### Security at a glance

- Read-only, loopback by default, optional bearer token
- Never reads process command lines or environments
- Without a token, any local process can query the service. Set one on shared machines
- An agent user in the `docker` group is root-equivalent, so the service and the hooks are not a security boundary against it

More: [security](docs/security.md).

---

## Development

You need the .NET SDK from [`global.json`](global.json), exactly that version ([how to get it](docs/development.md#sdk-version)), `clang` and `zlib1g-dev`.

```bash
dotnet test                                                        # unit tests
dotnet publish src/SysMon/SysMon.csproj -c Release -r linux-x64    # the AOT binary, or linux-arm64
bash tests/integration.sh                                          # end-to-end tests of that binary (curl, jq, socat)
docker build -t sysmon-mcp .                                       # container image
```

- **Code:** warnings are errors, and JSON handling uses no reflection (Native AOT).
- **Pull requests:** start with an issue, then open a pull request against `main`. CI must pass on x64 and arm64.
- **Issues:** add `sysmon-mcp --version`, the output of `sysmon-mcp --check` and the client with its version to a
  [bug report](https://github.com/felegy/sysmon-mcp/issues).

> ⚠️ `tests/pressure.sh` fills the memory until something is killed. Run it only on a disposable VM, and with `--dry-run` first.

Source layout, all tests and releases: [development guide](docs/development.md).

---

## Standards and license

- [Model Context Protocol](https://modelcontextprotocol.io): revisions `2026-07-28`, `2025-11-25`, `2025-06-18`, `2025-03-26`
  ([how they are handled](docs/protocol.md))
- [Linux PSI](https://docs.kernel.org/accounting/psi.html), [cgroup v2](https://docs.kernel.org/admin-guide/cgroup-v2.html),
  [sd_notify](https://www.freedesktop.org/software/systemd/man/latest/sd_notify.html)
- Related projects: [earlyoom](https://github.com/rfjakob/earlyoom), [Kairos](https://kairos.io)

Licensed under [MIT](LICENSE).
