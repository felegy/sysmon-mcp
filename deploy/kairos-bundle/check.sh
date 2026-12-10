#!/usr/bin/env bash
# Checks the Kairos bundle.
#   check.sh                 static: the yip file shape, and the embedded unit against deploy/systemd/sysmon-mcp.service
#   check.sh --image <ref>   also inspect a built bundle image and run its run.sh against temp roots (needs docker)
# Needs yq (mikefarah, v4).
set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
yaml="$root/deploy/kairos-bundle/90_sysmon-mcp.yaml"
ref_unit="$root/deploy/systemd/sysmon-mcp.service"
image=""

case "${1:-}" in
  "") ;;
  --image)
    image="${2:-}"
    [[ -n $image && $# -eq 2 ]] || { echo "usage: check.sh [--image <ref>]" >&2; exit 2; }
    ;;
  *) echo "usage: check.sh [--image <ref>]" >&2; exit 2 ;;
esac

fail() { echo "FAIL: $*" >&2; exit 1; }

command -v yq >/dev/null || fail "yq (mikefarah, v4) is required"
yq_version=$(yq --version)
[[ $yq_version == *mikefarah* ]] || fail "yq is not the mikefarah implementation"
[[ $yq_version =~ version\ v?4\. ]] || fail "yq v4 is required"

work=$(mktemp -d)
cname=sysmon-test-bundle-check
cleanup() {
  rm -rf "$work"
  if [[ -n $image ]]; then docker rm -f "$cname" >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT

first=$(head -n 1 "$yaml")
[[ $first == "#cloud-config" ]] || fail "the first line must be #cloud-config"

# Shape: one boot step with one file and the three commands, in this order.
yq -e '
  .name == "sysmon-mcp" and
  (.stages | keys | length == 1) and
  (.stages.boot | length == 1) and
  (.stages.boot[0] | keys | sort | join(",")) == "commands,files,if,name,only_service_manager" and
  .stages.boot[0].only_service_manager == "systemd" and
  .stages.boot[0].if == "[ ! -f \"/run/cos/recovery_mode\" ]" and
  (.stages.boot[0].files | length == 1) and
  .stages.boot[0].files[0].path == "/etc/systemd/system/sysmon-mcp.service" and
  .stages.boot[0].files[0].permissions == 0644 and
  .stages.boot[0].files[0].owner == 0 and
  .stages.boot[0].files[0].group == 0 and
  (.stages.boot[0].commands | length == 3) and
  .stages.boot[0].commands[0] == "systemctl daemon-reload" and
  .stages.boot[0].commands[1] == "systemctl enable sysmon-mcp.service" and
  .stages.boot[0].commands[2] == "systemctl start --no-block sysmon-mcp.service"
' "$yaml" >/dev/null || fail "the yip file does not have the expected shape (stage, step, file path, commands)"

# Drift guard: the embedded unit may differ from the reference only by the header comment (everything before
# [Unit]), the ExecStart line and the added EnvironmentFile line (right after the active SYSMON_LISTEN line).
# The command substitution drops the trailing newlines (yq adds one after the block scalar's own).
printf '%s\n' "$(yq -r '.stages.boot[0].files[0].content' "$yaml")" > "$work/embedded.raw"

grep -qx 'ExecStart=/usr/local/bin/sysmon-mcp --http' "$work/embedded.raw" || fail "ExecStart line differs from the expected one"
[[ $(grep -c '^EnvironmentFile=' "$work/embedded.raw") -eq 1 ]] || fail "expected exactly one EnvironmentFile line"
grep -qx 'EnvironmentFile=-/usr/local/etc/sysmon-mcp.env' "$work/embedded.raw" || fail "EnvironmentFile line differs from the expected one"
after=$(grep -A1 -x 'Environment=SYSMON_LISTEN=tcp://127.0.0.1:8765' "$work/embedded.raw" | tail -n 1)
[[ $after == 'EnvironmentFile=-/usr/local/etc/sysmon-mcp.env' ]] \
  || fail "EnvironmentFile must come right after the Environment=SYSMON_LISTEN line"

# Normalize: drop the header, restore the reference ExecStart, drop the EnvironmentFile line.
[[ $(grep -c '^ExecStart=' "$ref_unit") -eq 1 ]] || fail "the reference unit must have exactly one ExecStart line"
ref_exec=$(grep '^ExecStart=' "$ref_unit")
sed -n '/^\[Unit\]$/,$p' "$work/embedded.raw" \
  | awk -v exec_line="$ref_exec" '/^ExecStart=/ { print exec_line; next } /^EnvironmentFile=/ { next } { print }' \
  > "$work/embedded.norm"
if ! diff -u "$ref_unit" "$work/embedded.norm"; then
  fail "the embedded unit drifted from deploy/systemd/sysmon-mcp.service (diff above: reference vs embedded)"
fi
echo "ok: yip file shape and embedded unit"

[[ -z $image ]] && exit 0

command -v docker >/dev/null || fail "docker is required for --image"
version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' "$root/src/SysMon/SysMon.csproj" | head -n 1)
[[ -n $version ]] || fail "could not read <Version> from the csproj"

# The installer must at least parse (dash if available, else sh).
if command -v dash >/dev/null; then dash -n "$root/deploy/kairos-bundle/run.sh"; else sh -n "$root/deploy/kairos-bundle/run.sh"; fi

docker rm -f "$cname" >/dev/null 2>&1 || true
docker create --name "$cname" "$image" /run.sh >/dev/null
docker export "$cname" > "$work/image.tar"
tar -tvf "$work/image.tar" > "$work/listing"
cat "$work/listing"

# Columns of tar -tv: mode owner size date time name. Only these entries may exist, besides the mount points
# and files that docker itself adds to every exported container (they are not image content).
bad=$(awk '
  {
    mode = $1; name = $6
    if (name == ".dockerenv" || name == "dev/" || name ~ /^dev\// || name == "proc/" || name == "sys/") next
    if (name == "etc/" || name == "etc/hostname" || name == "etc/hosts" || name == "etc/mtab" || name == "etc/resolv.conf") next
    if (name == "payload/" && mode == "drwxr-xr-x") next
    if (name == "run.sh" && mode == "-rwxr-xr-x") next
    if (name == "payload/sysmon-mcp" && mode == "-rwxr-xr-x") next
    if (name == "payload/90_sysmon-mcp.yaml" && mode == "-rw-r--r--") next
    print
  }' "$work/listing")
[[ -z $bad ]] || fail "unexpected entries in the bundle image:"$'\n'"$bad"
for f in run.sh payload/ payload/sysmon-mcp payload/90_sysmon-mcp.yaml; do
  grep -q " ${f}\$" "$work/listing" || fail "missing ${f} in the bundle image"
done

mkdir "$work/x"
tar -xf "$work/image.tar" -C "$work/x" run.sh payload
cmp "$work/x/payload/90_sysmon-mcp.yaml" "$yaml" || fail "the yip file in the image differs from the repository copy"
printed=$("$work/x/payload/sysmon-mcp" --version)
echo "$printed"
printed=${printed#sysmon-mcp }
[[ $printed == "$version" || $printed == "$version+"* ]] || fail "--version does not match the csproj version ${version}"

# Run the extracted installer the way kairos-agent does (cwd = the extract dir, CONTAINERDIR set), against temp roots.
run_installer() { (cd "$work/x" && CONTAINERDIR="$work/x" SYSMON_BUNDLE_ROOT="$1" ./run.sh); }
mode_of() { stat -c '%a' "$1"; }
expect_mode() { [[ $(mode_of "$1") == "$2" ]] || fail "$1 has mode $(mode_of "$1"), expected $2"; }

# (a) empty root: files and created directories.
ra="$work/root-a"; mkdir "$ra"
run_installer "$ra"
expect_mode "$ra/usr/local/bin/sysmon-mcp" 755
expect_mode "$ra/usr/local/cloud-config/90_sysmon-mcp.yaml" 644
expect_mode "$ra/usr/local/bin" 755
expect_mode "$ra/usr/local/cloud-config" 700
cmp "$ra/usr/local/cloud-config/90_sysmon-mcp.yaml" "$yaml" || fail "(a) installed yip file differs"
echo "ok: (a) empty root"

# (b) existing cloud-config dir with mode 0770 and another file: mode and file stay.
rb="$work/root-b"; mkdir -p "$rb/usr/local/cloud-config"
chmod 0770 "$rb/usr/local/cloud-config"
echo secret > "$rb/usr/local/cloud-config/10_other.yaml"
run_installer "$rb"
expect_mode "$rb/usr/local/cloud-config" 770
[[ $(cat "$rb/usr/local/cloud-config/10_other.yaml") == secret ]] || fail "(b) the other file was touched"
expect_mode "$rb/usr/local/cloud-config/90_sysmon-mcp.yaml" 644
echo "ok: (b) existing 0770 directory untouched"

# (c) second run over (b): idempotent, no .new leftovers.
run_installer "$rb"
expect_mode "$rb/usr/local/cloud-config" 770
[[ -z $(find "$rb" -name '*.new') ]] || fail "(c) .new leftovers"
cmp "$rb/usr/local/cloud-config/90_sysmon-mcp.yaml" "$yaml" || fail "(c) installed yip file differs"
echo "ok: (c) idempotent second run"
echo "ok: bundle image contents"
