#!/bin/sh
# Installer of the sysmon-mcp Kairos run:// bundle. kairos-agent extracts the bundle image into a temp dir,
# makes this script executable and runs it there with CONTAINERDIR=<that dir>. The payload is in payload/.
#
# Why run:// and not container://: a container:// bundle is applied onto / and also applies the metadata of the
# directory entries in the image (usr/, usr/local/ ...) to the existing directories. That fails on the read-only
# /usr of an immutable Kairos, and changes the mode of an existing /usr/local/cloud-config. This script creates
# directories only when they are missing and never changes an existing one.
#
# SYSMON_BUNDLE_ROOT is a test hook (used by check.sh): the target root, empty (the default) means the real /.
set -eu

src="${CONTAINERDIR:-$(pwd)}/payload"
root="${SYSMON_BUNDLE_ROOT:-}"

# Set the owner only as root, so the script can be tested unprivileged.
if [ "$(id -u)" -eq 0 ]; then
  owner="-o 0 -g 0"
else
  owner=""
fi

# mkdir -p only when the directory is missing: the mode of an existing directory is never touched.
ensure_dir() {
  [ -d "$1" ] && return 0
  # shellcheck disable=SC2086
  install -d $owner -m "$2" "$1"
}

# Atomic install: write a .new file in the target directory, then rename it (works while the binary runs).
install_file() {
  mode="$1"
  from="$2"
  to="$3"
  # shellcheck disable=SC2086
  install $owner -m "$mode" "$from" "$to.new"
  mv -f "$to.new" "$to"
  echo "installed $to"
}

ensure_dir "$root/usr/local/bin" 0755
ensure_dir "$root/usr/local/cloud-config" 0700
ensure_dir "$root/usr/local/share" 0755
ensure_dir "$root/usr/local/share/sysmon-mcp" 0755
ensure_dir "$root/usr/local/share/sysmon-mcp/hooks" 0755

install_file 0755 "$src/sysmon-mcp" "$root/usr/local/bin/sysmon-mcp"
install_file 0644 "$src/90_sysmon-mcp.yaml" "$root/usr/local/cloud-config/90_sysmon-mcp.yaml"
# The hook configs are only stored here; the yip file copies them into /etc at boot when SYSMON_HOOKS=1.
install_file 0644 "$src/hooks/claude-managed-settings.json" "$root/usr/local/share/sysmon-mcp/hooks/claude-managed-settings.json"
install_file 0644 "$src/hooks/copilot-policy.json" "$root/usr/local/share/sysmon-mcp/hooks/copilot-policy.json"

# Not `kairos-agent run-stage boot`: it reruns every boot step of the system, even with
# --override-cloud-init-paths (checked on Kairos v0.4.10, kairos-agent v2.26.0).
echo "sysmon-mcp installed. The service is written and started at the next boot: reboot to start it."
