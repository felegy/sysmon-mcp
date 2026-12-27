# sysmon-mcp Kairos bundle

A [Kairos](https://kairos.io) `run://` bundle that installs `sysmon-mcp` as a systemd service on an immutable OS.
Image: `ghcr.io/felegy/sysmon-mcp-bundle` (multi-arch, same tags as the main image).

## What it contains

Exactly five files in the image (`FROM scratch`, no OS):

| Path in the image | Purpose |
|---|---|
| `/run.sh` | the installer (POSIX sh), run by `kairos-agent` on the host |
| `/payload/sysmon-mcp` | the Native AOT binary, installed to `/usr/local/bin/sysmon-mcp` (0755) |
| `/payload/90_sysmon-mcp.yaml` | a yip file, installed to `/usr/local/cloud-config/` (0644); it writes the unit, the state mount unit and a drop-in, enables and starts the service on every boot, and (opt-in) installs the client hook configs |
| `/payload/hooks/claude-managed-settings.json`, `/payload/hooks/copilot-policy.json` | the client hook configs from `deploy/hooks`, installed to `/usr/local/share/sysmon-mcp/hooks/` (0644); stored only, see [Client hooks](#client-hooks-opt-in) |

`kairos-agent` extracts a `run://` bundle into a temp dir and runs `./run.sh` there. `run.sh` creates `/usr/local/bin`
(0755), `/usr/local/cloud-config` (0700) and `/usr/local/share/sysmon-mcp/hooks` (0755) only if they are missing, never changes an existing directory, and writes each
file atomically (a temp name, then `mv`), so it also works while the binary runs. On an immutable Kairos only `/usr/local`
is persistent and writable (`/usr` is read-only, most of `/etc` is rebuilt at boot). The yip file recreates
`/etc/systemd/system/sysmon-mcp.service` (and the files below) at each boot. Kairos reads `/usr/local/cloud-config/*.yaml` at boot.

### Why run:// and not container://

Both facts were observed on a Kairos test VM:

- A `container://` bundle is applied onto `/` and also applies the metadata (chown, chmod) of the directory entries in the
  image to the existing directories. On Kairos `/usr` is read-only, so the install fails with
  `failed to Lchown "/usr" ... read-only file system`.
- Where the root is writable, it overwrote the mode of the existing `/usr/local/cloud-config` (0770 became 0755), a
  directory that can hold other, possibly secret, cloud-configs.

`SYSMON_BUNDLE_ROOT` (the target root of `run.sh`, empty means `/`) is only a test hook for `check.sh`.

The unit is `deploy/systemd/sysmon-mcp.service` with two changes: `ExecStart=/usr/local/bin/sysmon-mcp --http` and
`EnvironmentFile=-/usr/local/etc/sysmon-mcp.env`. `check.sh` guards against drift.

## Install

A bundle runs once, when it is installed; its files then persist in `/usr/local`.

```bash
# online
sudo kairos-agent install-bundle run://ghcr.io/felegy/sysmon-mcp-bundle:0.11.1

# offline: docker save the image, copy the tarball, install it (flags go before the target)
docker save -o bundle.tar ghcr.io/felegy/sysmon-mcp-bundle:0.11.1
sudo kairos-agent install-bundle --local-file run:///path/to/bundle.tar
```

Or in the cloud-config, at first boot (or under `install:`):

```yaml
bundles:
  - targets:
      - run://ghcr.io/felegy/sysmon-mcp-bundle:0.11.1
```

The yip file runs at boot, so the service is written and started at the next boot: reboot after installing.
Do not use `kairos-agent run-stage boot` instead, because it reruns every boot step of the system, even with
`--override-cloud-init-paths`. `install-bundle` does not show the output of `run.sh`; check the two files instead
(see [Verify](#verify)).

## Configure

Put settings into `/usr/local/etc/sysmon-mcp.env` (root:root, 0600), see
[`sysmon-mcp.env.example`](sysmon-mcp.env.example), then `sudo systemctl restart sysmon-mcp`. It can override the listen
address, the token (`SYSMON_TOKEN`), the thresholds and the log level. This is the portable way.

A drop-in in `/etc/systemd/system/sysmon-mcp.service.d/` also works (`/etc/systemd` is persistent on Kairos; the bundle's own
drop-in is `50-kairos-state.conf`, do not edit it: it is rewritten at every boot).

The Unix-socket variant needs a static `sysmon` user and a drop-in; see the
[deployment guide](../../docs/deployment.md#deployment-systemd). It is not wired in this bundle.

## Client hooks (opt-in)

The hooks make Claude Code and Copilot CLI ask the service for the health status on every tool call (a warning as
context, a denial of heavy commands such as `docker` or `make` while the status is `critical`). See the
[hooks guide](../../docs/hooks.md#client-hooks---hook) for what they do. The bundle only stores the two config files; the second
boot step of the yip file installs them when `/usr/local/etc/sysmon-mcp.env` has the line

```
SYSMON_HOOKS=1
```

(only that exact line; the step reads the env file with `grep` for it and for the `SYSMON_LISTEN` and `SYSMON_HOOK_*` lines,
nothing else). At that boot it writes, as root:root 0644 (directories 0755):

- `/etc/claude-code/managed-settings.d/50-sysmon-mcp.json` (Claude Code managed settings: a user cannot disable them),
- `/etc/github-copilot/policy.d/sysmon-mcp.json` (Copilot CLI policy hooks: root-owned, not group- or world-writable, a user cannot disable them),
- `/etc/sysmon-mcp-hook.env` (the settings of the hooks, the only place they read them from; see the
  [hooks guide](../../docs/hooks.md#settings)).

`/etc` is rebuilt at every Kairos boot, so removing the line (or the bundle) and rebooting removes them. The step
does not run in recovery mode.

**Token.** The config files are world-readable and never contain a token. If the service uses `SYSMON_TOKEN`, put the
same token alone into `/usr/local/etc/sysmon-mcp-hook.token` (owner root, group = the agents' group, mode 0640, for
example `install -m 0640 -o root -g <agent group> /dev/stdin /usr/local/etc/sysmon-mcp-hook.token`). You create it; the
bundle does not. If the file exists at boot, the step writes its path as `SYSMON_TOKEN_FILE` into `/etc/sysmon-mcp-hook.env`; if it
does not, nothing is written (a hook with a missing token file fails without context). The `SYSMON_LISTEN=` and `SYSMON_HOOK_*=`
lines of the env file are copied there too. Create or change the token file before the reboot that installs the hooks.

## Event history (persistent state)

The `events` tool keeps its history in `events.jsonl` in the service's state directory (`StateDirectory=sysmon-mcp`, which
with `DynamicUser=yes` is `/var/lib/private/sysmon-mcp`; see the [tools guide](../../docs/tools.md#event-history)). On a normal
distribution that survives restarts and reboots. **On Kairos `/var/lib` is not persistent** (only listed bind paths such as
`/var/lib/docker`, `/var/log` and `/usr/local` are), so the boot step of the yip file, before it starts the service:

The mount is a systemd unit, not a command of the boot step, because systemd starts the service by itself early in the
boot, from the unit and the `multi-user.target.wants` symlink in `/etc/systemd`, which **is persistent on Kairos**
(`findmnt -T /etc/systemd` shows `COS_PERSISTENT[/.state/etc-systemd.bind]`). That happens about five seconds before the
yip boot stage runs. A mount made by the boot stage therefore comes too late: the service would already have loaded an
empty history from the non-persistent `/var/lib` (or, on the first boot after an install or upgrade, started from the
previous unit without `StateDirectory=` and run memory-only), and the later mount would cover that directory while the
running process still wrote to it.

The boot step, which does not run in recovery mode, writes into `/etc/systemd/system` (all root:root 0644):

- `var-lib-private-sysmon\x2dmcp.mount` (the name is `systemd-escape -p --suffix=mount /var/lib/private/sysmon-mcp`): a
  bind mount (`What=/usr/local/var/lib/sysmon-mcp`, `Where=/var/lib/private/sysmon-mcp`, `Type=none`, `Options=bind`) with
  `RequiresMountsFor=/usr/local/var/lib/sysmon-mcp` and `DirectoryMode=0700`, so a mount point that systemd has to create
  (and `/var/lib/private`) is 0700 root, which `DynamicUser=` requires. Default dependencies stay on (clean unmount at shutdown).
  No `[Install]` section: the service pulls it in.
- `sysmon-mcp.service.d/50-kairos-state.conf`: `[Unit]` `RequiresMountsFor=/var/lib/private/sysmon-mcp`. The Kairos-only
  ordering lives in a drop-in, so the unit stays the generic `deploy/systemd/sysmon-mcp.service`.

and runs `mkdir -p -m 0700` for `/usr/local/var/lib/sysmon-mcp` and `/var/lib/private` (an existing directory keeps its mode),
`daemon-reload`, `systemctl enable sysmon-mcp.service`, `systemctl start --no-block` of the mount unit and then of the service.
From the second boot on, systemd starts the service by itself only after the mount, so the process starts with
`STATE_DIRECTORY` set to the persistent directory. If the service is already running at that point and was started without
the mount (the mount unit is not active, or the loaded unit does not list `/var/lib/private/sysmon-mcp` in
`RequiresMountsFor`: the first boot after installing or upgrading from 0.4.0), the step runs `systemctl restart --no-block`
instead of `start`. The check is made on the loaded state before `daemon-reload`; it does not depend on file times or
contents (yip rewrites the files at every boot), so a normal boot restarts nothing. The starts are `--no-block` because
a blocking start from the boot stage can deadlock.

When the service starts, systemd chowns the directory (on the persistent side of the bind mount) to the dynamic user.
The history lives in `/usr/local/var/lib/sysmon-mcp/events.jsonl` (about 1 MiB at most, events older than 48 h are
dropped). One reboot after upgrading from 0.4.0 applies all of this.

**Verify on the VM** (`check.sh` tests the unit contents, the escaping and the start/restart decision with a stubbed
`systemctl`; the real boot is not testable offline). After the reboot that follows the install or upgrade:

```bash
findmnt /var/lib/private/sysmon-mcp                  # the bind mount from the persistent partition
systemctl show sysmon-mcp -p RequiresMountsFor       # lists /var/lib/private/sysmon-mcp
journalctl -u sysmon-mcp -b -o cat | grep events=    # events=persistent
```

and the `events` tool says `persistent: true` (change the status once, for example with
`SYSMON_THRESHOLDS=ram_warn=99,ram_crit=98` in the env file). After a second `sudo reboot` the same event is still returned,
`journalctl -b -u sysmon-mcp` shows the service starting after `var-lib-private-sysmon\x2dmcp.mount`, and
`ls -ln /usr/local/var/lib/sysmon-mcp` shows the file owned by the dynamic user.

## Update

Re-run `install-bundle` with the new tag, then `sudo systemctl restart sysmon-mcp`.

## Remove

```bash
sudo rm /usr/local/bin/sysmon-mcp /usr/local/cloud-config/90_sysmon-mcp.yaml
sudo rm -r /usr/local/share/sysmon-mcp   # the stored hook configs; the ones in /etc disappear at the next boot
sudo systemctl disable --now sysmon-mcp
sudo systemctl stop 'var-lib-private-sysmon\x2dmcp.mount'
sudo rm /etc/systemd/system/sysmon-mcp.service '/etc/systemd/system/var-lib-private-sysmon\x2dmcp.mount'
sudo rm -r /etc/systemd/system/sysmon-mcp.service.d
sudo systemctl daemon-reload
```

Do the removal in this order: without the yip file the unit is not written again after the next boot.

## Verify

```bash
systemctl status sysmon-mcp
journalctl -u sysmon-mcp -n 20 -o cat
curl -s -H 'Content-Type: application/json' -H 'MCP-Protocol-Version: 2026-07-28' -H 'Mcp-Method: server/discover' \
  -d '{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}' \
  http://127.0.0.1:8765/mcp
/usr/local/bin/sysmon-mcp --check
```

Add `-H "Authorization: Bearer <token>"` to the curl if `SYSMON_TOKEN` is set.

## Check the bundle (development)

```bash
bash deploy/kairos-bundle/check.sh                                   # yip file shape, unit drift, mount unit and drop-in, start/restart step, hook configs, hooks step (needs yq v4)
docker build -f deploy/kairos-bundle/Dockerfile -t sysmon-mcp-bundle .   # from the repo root
bash deploy/kairos-bundle/check.sh --image sysmon-mcp-bundle         # exactly the five files; run.sh against temp roots
```
