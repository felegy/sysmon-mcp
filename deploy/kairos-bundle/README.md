# sysmon-mcp Kairos bundle

A [Kairos](https://kairos.io) container bundle that installs `sysmon-mcp` as a systemd service on an immutable OS.
Image: `ghcr.io/felegy/sysmon-mcp-bundle` (multi-arch, same tags as the main image).

## What it contains

Exactly two files:

| Path in the image | Purpose |
|---|---|
| `/usr/local/bin/sysmon-mcp` | the Native AOT binary (0755) |
| `/usr/local/cloud-config/90_sysmon-mcp.yaml` | a yip file (0644) that writes the unit, enables and starts the service on every boot |

Kairos extracts a `container://` bundle onto `/`. On an immutable Kairos only `/usr/local` is persistent and writable
(`/usr` is read-only, most of `/etc` is rebuilt at boot), so the image holds nothing else. The yip file recreates
`/etc/systemd/system/sysmon-mcp.service` at each boot. Kairos reads `/usr/local/cloud-config/*.yaml` at boot.

The unit is `deploy/systemd/sysmon-mcp.service` with two changes: `ExecStart=/usr/local/bin/sysmon-mcp --http` and
`EnvironmentFile=-/usr/local/etc/sysmon-mcp.env`. `check.sh` guards against drift.

## Install

A bundle runs once, when it is installed; its files then persist in `/usr/local`.

```bash
# online
sudo kairos-agent install-bundle container://ghcr.io/felegy/sysmon-mcp-bundle:0.1.0

# offline: docker save the image, copy the tarball, install it (flags go before the target)
docker save -o bundle.tar ghcr.io/felegy/sysmon-mcp-bundle:0.1.0
sudo kairos-agent install-bundle --local-file container:///path/to/bundle.tar
```

Or in the cloud-config, at first boot (or under `install:`):

```yaml
bundles:
  - targets:
      - container://ghcr.io/felegy/sysmon-mcp-bundle:0.1.0
```

The yip file runs at boot, so the service is written and started at the next boot (reboot after installing).

## Configure

Put settings into `/usr/local/etc/sysmon-mcp.env` (root:root, 0600), see
[`sysmon-mcp.env.example`](sysmon-mcp.env.example), then `sudo systemctl restart sysmon-mcp`. It can override the listen
address, the token (`SYSMON_TOKEN`), the thresholds and the log level. This is the portable way.

A drop-in in `/etc/systemd/system/sysmon-mcp.service.d/` also works, but whether `/etc/systemd` persists depends on the
Kairos image.

The Unix-socket variant needs a static `sysmon` user and a drop-in; see the
[main README](../../README.md#deployment-systemd). It is not wired in this bundle.

## Update

Re-run `install-bundle` with the new tag, then `sudo systemctl restart sysmon-mcp`.

## Remove

```bash
sudo rm /usr/local/bin/sysmon-mcp /usr/local/cloud-config/90_sysmon-mcp.yaml
sudo systemctl disable --now sysmon-mcp
sudo rm /etc/systemd/system/sysmon-mcp.service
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
bash deploy/kairos-bundle/check.sh                                   # yip file shape and unit drift (needs yq v4)
docker build -f deploy/kairos-bundle/Dockerfile -t sysmon-mcp-bundle .   # from the repo root
bash deploy/kairos-bundle/check.sh --image sysmon-mcp-bundle         # the image holds exactly the two files
```
