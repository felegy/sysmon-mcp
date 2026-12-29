# Development

Building, testing and finding your way around. For using sysmon-mcp, see the [README](../README.md).

## Background

The target is an agent VM (Ubuntu, 8 GB RAM) with **zram** swap (~3.9 GiB) and **earlyoom**. earlyoom kills
the largest process when available RAM is below 5% **and** free swap is below 10% (`-m 5 -s 10`). Agents often
start many containers in parallel and cannot see the machine's memory state, so earlyoom kills their work
without warning (exit 137, `OOMKilled=false`). sysmon-mcp gives agents that view and warns them before the kill.

The original proof of concept (a single file, legacy MCP only, no tests) is kept in
[`docs/poc/`](poc/Program.cs) for reference. The design brief is in
[`sysmon-mcp-agent-prompt.md`](../sysmon-mcp-agent-prompt.md).

## Build

Requirements: exactly the .NET SDK version in [`global.json`](../global.json) (see [SDK version](#sdk-version)), `clang` and
`zlib1g-dev` (the Native AOT toolchain).

```bash
dotnet publish src/SysMon/SysMon.csproj -c Release -r linux-x64     # also linux-arm64
```

The binary is `src/SysMon/bin/Release/net10.0/linux-x64/publish/sysmon-mcp` (next to a `.dbg` symbol file that you
do not need to ship). The build has zero warnings (warnings are errors) and no reflection-based JSON.

Measured on x64 (approximate): binary **5.2 MiB** (5,446,424 bytes), idle **RSS 14 to 15 MiB** (HTTP mode, 3 to 60 seconds after
start, no clients). `--version` prints the version, plus `+<git commit>` when built in a git checkout. The images and bundles built by CI carry it too; a local `docker build` can pass `--build-arg SOURCE_REVISION=$(git rev-parse HEAD)` (without it the bare version is printed).

```bash
dotnet test        # unit tests (xUnit, Microsoft.Testing.Platform)
```

Prebuilt `linux-x64` and `linux-arm64` binaries are attached to each
[GitHub Release](https://github.com/felegy/sysmon-mcp/releases) as `sysmon-mcp-<version>-linux-<arch>.tar.gz`,
together with `SHA256SUMS`. Verify a download with `sha256sum -c --ignore-missing SHA256SUMS` and
`gh attestation verify <tarball> --repo felegy/sysmon-mcp` (build provenance).

## SDK version

The SDK is pinned to one exact version, in `global.json` (`rollForward: disable`) and as version and digest in both Dockerfiles. A build of a
commit therefore uses the same compiler everywhere, and an update is a change that can be reviewed and reverted.

It also decides what users run: Native AOT compiles the .NET runtime into the binary. **A security fix in the .NET runtime reaches users only
through a new SDK and a new release of sysmon-mcp**, not through updating .NET on their machine.

- **Patches** (monthly, second Tuesday): Dependabot proposes `global.json` and the images in one pull request. Merged within a week, at once if a
  CVE affects the server or the hooks; such a fix gets its own release.
- **Feature bands** (10.0.4xx to 10.0.5xx) and **new .NET versions** are planned, with an issue; Dependabot ignores them. We stay on LTS versions; .NET 10 is supported until
  2028-11-14.
- **All pins agree.** The build stage of the images reads `global.json`, so a wrong image fails the image job in CI. The lock file and the hashes
  below belong to one SDK too. Dependabot cannot update them, so its SDK pull request stays red until `update-locks.sh` has run on its branch.

How to do and test an update is in the [`update-sdk`](../.claude/skills/update-sdk/SKILL.md) skill. `sdk-status.sh` there shows what is pinned and what is newer.

**Getting that version.** Distribution packages often have another one. Without root, next to other SDKs:

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
bash dotnet-install.sh --jsonfile global.json          # into ~/.dotnet
export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
```

Or without installing anything, in the image that CI uses:

```bash
sdk=$(sed -n 's/^FROM \(.*\) AS build$/\1/p' Dockerfile)
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$PWD:/src" -w /src "$sdk" dotnet test -c Release
```

## Packages

The server has no NuGet dependencies of its own, but the SDK downloads the compiler and the runtime that end up in the binary. Their content is
checked against hashes in the repository:

| Where | Covers | Checked by |
|---|---|---|
| `src/SysMon/packages.lock.json` | the Native AOT compiler, the trimmer | NuGet |
| `tests/SysMon.Tests/packages.lock.json` | xUnit, the test SDK and everything they bring | NuGet |
| `src/SysMon/PackageDownloads.targets` | what the SDK downloads for itself and NuGet does not lock: **the runtime that is linked into the binary**, the app hosts, the compiler for the build machine | a target in the same file, before compiling |

- CI and the image builds restore in locked mode: a lock file that does not match fails the build. Locally a restore updates the lock file, so look
  at the diff before you commit it.
- `nuget.config` allows nuget.org only, and the package folder of the SDK is switched off, because distributions put own builds with other
  hashes there.
- Restore without `-r`: it changes the runtime identifiers of the project, and the lock file no longer matches. `dotnet publish -r` is fine.
- After an SDK update: `bash .claude/skills/update-sdk/scripts/update-locks.sh`. After a change in `Directory.Packages.props`: `dotnet restore`.
- **Limit:** a package is checked when it is downloaded and unpacked. Files that somebody changes later in the package cache are not noticed. CI
  therefore builds a release (a tag) without the caches that other runs can write, neither for packages nor for image layers.

Dependabot ([`.github/dependabot.yml`](../.github/dependabot.yml)):

| Group | When | Waits after a release | Completed by hand |
|---|---|---|---|
| `dotnet`: SDK and images | Thursday, after the Tuesday of the .NET releases | no, or the fix would come a week later | `update-locks.sh` on its branch |
| `tests`: test packages | weekly | 7 days | nothing, it updates the lock file |
| `actions` | weekly | 3 days (the default) | nothing |

## Tests

| Command | Covers |
|---|---|
| `dotnet test` | The unit tests (xUnit): `/proc`, `/proc/diskstats` and cgroup fixture parsers, thresholds, hysteresis, health assessment, peaks ring, header validation (including the base64 sentinel), era selection, MCP dispatch and tools, HTTP reader and server, stdio transport, push hub, event store and recorder, configuration, listen addresses, logging, sd_notify, client hooks |
| `bash tests/integration.sh [binary]` | 87 checks (85 without `socat`) against the published AOT binary (default path under `src/SysMon/bin/Release/net10.0/linux-x64/publish/`): `SYSMON_WATCH_CGROUPS` (`watched` empty by default, the cgroup2 root present), TCP, Unix socket and TCP with token (both eras, error codes, Origin, token, push streams, keepalive), stdio (modern and legacy), sd_notify (`READY=1`, `STOPPING=1`), `--hook` (deny, context, fail open), the GC budget (a 20 s `top_memory_processes` loop keeps VmHWM under 40 MiB, with and without an emulated 128 MiB gen0 budget; `health` and `peaks` report the server RSS), 3000 requests of 60 KB, 100 at a time (VmHWM under 96 MiB), 413 for requests of 1 MB, the usage text (`--help`, every variable of the configuration guide). Needs `bash`, `curl`, `jq`; the sd_notify part needs `socat` and is skipped without it |
| `bash tests/glibc.sh BINARY` | The binary needs no newer glibc than the one in the requirements of the README. CI runs it for the tarball and the Kairos bundle. If it fails after an update of the SDK or the build image, the new version belongs into the README, [deployment](deployment.md#requirements) and the release notes |
| `bash tests/hook-load.sh [--duration S] [--out DIR]`, `--report DIR` | The client hooks against a running service, every few seconds: the pre hook with a heavy command and the post hook, for Claude Code and Copilot CLI. It makes no load itself. At the end it checks that every heavy command was refused at `critical`, no hook took 15 s, each kill was explained once per client, and the service was not restarted. The log directory has every call with status, decision and duration |
| `bash tests/pressure.sh [--containers N] [--mb MIB] [--duration S] [--hooks] [--yes] [--dry-run] [--help]` | **Manual, on the target VM only.** Starts memory hogs in Docker containers until earlyoom acts, records both push streams and a per-second `health` sample, then prints a timeline: first `warn`/`critical` push, earlyoom kills, minimum RAM %, and whether sysmon-mcp survived. With `--hooks` it also runs `tests/hook-load.sh` and ends with exit code 1 if a hook failed. Reads `SYSMON_URL` and `SYSMON_TOKEN`. Use `--dry-run` first. Each hog holds base64 of `/dev/urandom` (zram cannot compress it away). If the user cannot read the system journal, the kill lines come from the `earlyoom` tool. Results from the test VM: see [Deployment](deployment.md#deployment-systemd) |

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
  hook-load.sh                  client hooks in a loop, with a verdict
  glibc.sh                      the needed C library against the README
deploy/
  systemd/sysmon-mcp.service    hardened unit (TCP active, Unix socket variant commented)
  sysusers.d/sysmon.conf        static user for the Unix socket variant
docs/                           the guides, see docs/README.md
docs/poc/                       the original proof of concept
Dockerfile                      chiseled Ubuntu 24.04 image
```

## How it works

- **Monitor loop:** one dedicated thread samples every `SYSMON_INTERVAL_MS`. It escalates at once and
  de-escalates only after **5 consecutive calmer samples** (hysteresis), and then only down to the worst level seen
  in that calm run. It feeds the `peaks` ring buffer (one hour of samples, at most 20000 samples, at most 256
  transitions).
- **Not implemented:** pushing at once on a real earlyoom kill and recording the victim in `peaks`. The server does
  follow the earlyoom journal (one long-lived `journalctl -f` child, restarted with a 2 s to 60 s backoff, killed on
  shutdown) to keep the last 50 lines for the `earlyoom` tool; if the follower is down, the tool falls back to a
  cached one-shot read. A second follower with the same process handling (`journalctl -k -n 200 -f`, kernel messages of
  this boot) keeps the kernel OOM kills; see [Kernel OOM kills](tools.md#kernel-oom-kills).

## Skills for coding agents

The recurring work is written down as [agent skills](https://agentskills.io) in [`.claude/skills/`](../.claude/skills). Claude Code reads them
there, and Codex CLI and Copilot CLI through the link `.agents/skills`.

| Skill | For |
|---|---|
| `ship-change` | From an issue to a pull request |
| `run-checks` | The checks of CI on your machine, red CI, flaky tests |
| `mcp-surface` | Tools, fields, settings, health rules, hook texts |
| `compatibility` | What must not break, and comparing a build with the last release |
| `cut-release` | Version, release notes, verifying a release |
| `update-sdk` | The pinned .NET SDK and base images: status, update, tests |
| `security-audit` | Reviewing the repo or a change for security |
| `live-client-test` | Forced states and measurements with real clients |

Change a skill in the same pull request as the process it describes.

## Contributing and releases

- Changes start with an issue and go into `main` through a pull request. CI builds without warnings, runs the unit and integration
  tests on x64 and arm64 and smoke-tests the container image and the Kairos bundle.
- A release is a `vX.Y.Z` tag on `main`; it must match the version in
  [`src/SysMon/SysMon.csproj`](../src/SysMon/SysMon.csproj). CI then attaches the binaries and `SHA256SUMS` and pushes both images.
- With the version also change the pinned versions in the [README](../README.md) (tarball, bundle and container image), [`docs/deployment.md`](deployment.md) and
  [`deploy/kairos-bundle/README.md`](../deploy/kairos-bundle/README.md).
