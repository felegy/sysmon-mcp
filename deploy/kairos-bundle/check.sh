#!/usr/bin/env bash
# Checks the Kairos bundle.
#   check.sh                 static: the yip file shape, the embedded unit against deploy/systemd/sysmon-mcp.service,
#                            the hook configs in deploy/hooks, and the hooks step run against temp roots
#   check.sh --image <ref>   also inspect a built bundle image and run its run.sh against temp roots (needs docker)
# Needs yq (mikefarah, v4). The hook configs in deploy/hooks are the only copy; the image build ships them, and --image
# compares the shipped files with them.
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

# Shape: two boot steps. The first has three files (the unit, the bind mount unit, the Kairos drop-in) and three
# commands (two mkdir, then the script that restarts or starts the service); the second (the opt-in hook configs) has one
# command and no files.
yq -e '
  .name == "sysmon-mcp" and
  (.stages | keys | length == 1) and
  (.stages.boot | length == 2) and
  (.stages.boot[0] | keys | sort | join(",")) == "commands,files,if,name,only_service_manager" and
  .stages.boot[0].only_service_manager == "systemd" and
  .stages.boot[0].if == "[ ! -f \"/run/cos/recovery_mode\" ]" and
  (.stages.boot[0].files | length == 3) and
  .stages.boot[0].files[0].path == "/etc/systemd/system/sysmon-mcp.service" and
  .stages.boot[0].files[1].path == "/etc/systemd/system/var-lib-private-sysmon\\x2dmcp.mount" and
  .stages.boot[0].files[2].path == "/etc/systemd/system/sysmon-mcp.service.d/50-kairos-state.conf" and
  (.stages.boot[0].files | all_c(.permissions == 0644 and .owner == 0 and .group == 0)) and
  (.stages.boot[0].commands | length == 3) and
  .stages.boot[0].commands[0] == "mkdir -p -m 0700 /usr/local/var/lib/sysmon-mcp" and
  .stages.boot[0].commands[1] == "mkdir -p -m 0700 /var/lib/private"
' "$yaml" >/dev/null || fail "the yip file does not have the expected shape (stage, step, file path, commands)"
yq -e '
  (.stages.boot[1] | keys | sort | join(",")) == "commands,if,name,only_service_manager" and
  .stages.boot[1].only_service_manager == "systemd" and
  (.stages.boot[1].if | contains("[ ! -f \"/run/cos/recovery_mode\" ]")) and
  (.stages.boot[1].if | contains("SYSMON_HOOKS=1")) and
  (.stages.boot[1].commands | length == 1)
' "$yaml" >/dev/null || fail "the hooks step of the yip file does not have the expected shape"
# The env file may hold the token: the hooks step may only grep it, for SYSMON_HOOKS=1 and the SYSMON_LISTEN line.
env_uses=$(yq -r '.stages.boot[1].if, .stages.boot[1].commands[0]' "$yaml" | grep -E 'envf|sysmon-mcp\.env' \
  | grep -vE '^\[ ! -f "/run/cos/recovery_mode" \] && grep -qsx "SYSMON_HOOKS=1" /usr/local/etc/sysmon-mcp\.env$|^ *envf=/usr/local/etc/sysmon-mcp\.env$|^ *listen=\$\(grep -s -m1 .\^SYSMON_LISTEN=. "\$envf" \| cut -d= -f2- \|\| true\)$' || true)
if [[ -n $env_uses ]]; then
  fail "the hooks step touches the env file other than by grep of SYSMON_HOOKS / SYSMON_LISTEN"
fi

# Drift guard: the embedded unit may differ from the reference only by the header comment (everything before
# [Unit]), the ExecStart line and the added EnvironmentFile line (right after the active SYSMON_LISTEN line).
# The command substitution drops the trailing newlines (yq adds one after the block scalar's own).
printf '%s\n' "$(yq -r '.stages.boot[0].files[0].content' "$yaml")" > "$work/embedded.raw"

grep -qx 'StateDirectory=sysmon-mcp' "$work/embedded.raw" || fail "the embedded unit lacks StateDirectory=sysmon-mcp"
grep -qx 'StateDirectoryMode=0700' "$work/embedded.raw" || fail "the embedded unit lacks StateDirectoryMode=0700"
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

# The bind mount unit and the Kairos drop-in. The file name must be what systemd-escape gives for the mount point
# (a literal backslash x2d), or systemd ignores the unit.
mount_name='var-lib-private-sysmon\x2dmcp.mount'
if command -v systemd-escape >/dev/null; then
  [[ $(systemd-escape -p --suffix=mount /var/lib/private/sysmon-mcp) == "$mount_name" ]] || fail "the mount unit name is not the systemd-escape of the mount point"
fi
yq -r '.stages.boot[0].files[1].content' "$yaml" > "$work/state.mount"
yq -r '.stages.boot[0].files[2].content' "$yaml" > "$work/50-kairos-state.conf"
for l in '[Unit]' 'RequiresMountsFor=/usr/local/var/lib/sysmon-mcp' '[Mount]' 'What=/usr/local/var/lib/sysmon-mcp' \
  'Where=/var/lib/private/sysmon-mcp' 'Type=none' 'Options=bind' 'DirectoryMode=0700'; do
  grep -qxF -- "$l" "$work/state.mount" || fail "the mount unit lacks the line: $l"
done
! grep -q '^\[Install\]' "$work/state.mount" || fail "the mount unit must have no [Install] section (the service pulls it in)"
grep -qxF 'RequiresMountsFor=/var/lib/private/sysmon-mcp' "$work/50-kairos-state.conf" || fail "the drop-in lacks RequiresMountsFor=/var/lib/private/sysmon-mcp"
[[ $(grep -vcE "^(#|$)" "$work/50-kairos-state.conf") -eq 2 ]] || fail "the drop-in has more than [Unit] and RequiresMountsFor"
# The generic unit must stay free of the Kairos-only ordering.
! grep -q 'RequiresMountsFor' "$ref_unit" "$work/embedded.raw" || fail "the unit itself must not carry RequiresMountsFor (it lives in the drop-in)"
echo "ok: mount unit and drop-in"

# The mkdir commands against a temp root: created 0700, an existing directory keeps its mode.
sroot="$work/state-root"; mkdir "$sroot"
run_mkdirs() { yq -r '.stages.boot[0].commands[0:2] | .[]' "$yaml" | sed -e "s|/usr/local/var|$sroot&|g" -e "s|/var/lib/private|$sroot&|g" | sh; }
run_mkdirs
[[ $(stat -c %a "$sroot/usr/local/var/lib/sysmon-mcp") == 700 ]] || fail "state step: the persistent directory is not 0700"
[[ $(stat -c %a "$sroot/var/lib/private") == 700 ]] || fail "state step: /var/lib/private is not 0700"
chmod 0750 "$sroot/usr/local/var/lib/sysmon-mcp"
run_mkdirs
[[ $(stat -c %a "$sroot/usr/local/var/lib/sysmon-mcp") == 750 ]] || fail "state step: an existing directory changed its mode"

# The start/restart script with a stub systemctl. It must restart only an active service that is started without the
# mount (mount unit inactive, or the loaded unit does not require the mount) and otherwise just start it; always with
# --no-block, always daemon-reload first.
yq -r '.stages.boot[0].commands[2]' "$yaml" > "$work/start-step.sh"
! grep -qE 'systemctl (start|restart)' "$work/start-step.sh" || ! grep -E 'systemctl (start|restart)' "$work/start-step.sh" | grep -qv -- '--no-block' \
  || fail "start step: a start or restart without --no-block"
stubs="$work/stubs"; mkdir "$stubs"
cat > "$stubs/systemctl" <<'STUB'
#!/bin/sh
# Answers from SC_SVC_ACTIVE, SC_MNT_ACTIVE (0/1) and SC_RMF (the RequiresMountsFor value); logs the other calls.
case "$1" in
  is-active) case "$3" in
    sysmon-mcp.service) [ "$SC_SVC_ACTIVE" = 1 ] ;;
    'var-lib-private-sysmon\x2dmcp.mount') [ "$SC_MNT_ACTIVE" = 1 ] ;;
    *) exit 3 ;;
  esac ;;
  show) printf '%s\n' "$SC_RMF" ;;
  *) echo "$*" >> "$SC_LOG" ;;
esac
STUB
chmod +x "$stubs/systemctl"
export SC_LOG="$work/sc.log"
expect_start() { # <name> <svc active> <mount active> <RequiresMountsFor> <start|restart>
  : > "$SC_LOG"
  SC_SVC_ACTIVE=$2 SC_MNT_ACTIVE=$3 SC_RMF=$4 PATH="$stubs:$PATH" sh "$work/start-step.sh"
  local want="daemon-reload
enable sysmon-mcp.service
start --no-block $mount_name
$5 --no-block sysmon-mcp.service"
  [[ $(cat "$SC_LOG") == "$want" ]] || { cat "$SC_LOG" >&2; fail "start step ($1): unexpected systemctl calls"; }
}
rmf='/usr/local/etc /var/lib/private/sysmon-mcp'
expect_start "service not running" 0 0 '' start
expect_start "normal boot, ordered by the drop-in" 1 1 "$rmf" start
expect_start "upgrade boot: started from the old unit" 1 1 '/usr/local/etc' restart
expect_start "service active, mount not active" 1 0 "$rmf" restart
expect_start "first boot: neither" 1 0 '' restart
unset SC_LOG
echo "ok: start/restart step (stubbed systemctl)"

# Hook configs: valid JSON, every command points at the installed binary and carries no token.
hooks_dir="$root/deploy/hooks"
yq -p json -o json -e '
  (([.hooks[][].hooks[].command] | length) == 3) and
  ([.hooks[][].hooks[].command] | all_c(test("^/usr/local/bin/sysmon-mcp --hook claude (pre|post)-tool-use$"))) and
  ((.hooks | keys | sort | join(",")) == "PostToolUse,PostToolUseFailure,PreToolUse") and
  ([.hooks[][].matcher] | all_c(. == "*")) and ([.hooks[][].hooks[].timeout] | all_c(. > 0 and . <= 10))
' "$hooks_dir/claude-managed-settings.json" >/dev/null || fail "deploy/hooks/claude-managed-settings.json is invalid or off the expected shape"
yq -p json -o json -e '
  (.version == 1) and ((.hooks | keys | sort | join(",")) == "postToolUse,preToolUse") and
  (([.hooks[][].bash] | length) == 2) and (([.hooks[][].bash] | all_c(test("^/usr/local/bin/sysmon-mcp --hook copilot (pre|post)-tool-use$")))) and
  ([.hooks[][].timeoutSec] | all_c(. > 0 and . <= 10)) and ([.hooks[][] | has("env")] | all_c(. == false))
' "$hooks_dir/copilot-policy.json" >/dev/null || fail "deploy/hooks/copilot-policy.json is invalid or off the expected shape"
! grep -qiE 'token|bearer' "$hooks_dir"/*.json || fail "a hook config mentions a token: it must come from SYSMON_TOKEN_FILE at install time"
echo "ok: hook configs"

# The hooks step run against a temp root (paths under /usr/local/share, /usr/local/etc and /etc are rewritten).
run_hooks_step() { # <root> ; prints nothing, installs into <root>
  local r=$1
  yq -r '.stages.boot[1].commands[0]' "$yaml" \
    | sed -e "s|/usr/local/share|$r&|g" -e "s|/usr/local/etc|$r&|g" -e "s|/etc/claude-code|$r&|g" -e "s|/etc/github-copilot|$r&|g" \
    > "$work/hooks-step.sh"
  sh "$work/hooks-step.sh"
}
seed_root() {
  mkdir -p "$1/usr/local/share/sysmon-mcp/hooks" "$1/usr/local/etc"
  cp "$hooks_dir"/*.json "$1/usr/local/share/sysmon-mcp/hooks/"
}
cl_out() { echo "$1/etc/claude-code/managed-settings.d/50-sysmon-mcp.json"; }
co_out() { echo "$1/etc/github-copilot/policy.d/sysmon-mcp.json"; }
# (1) no token file, no env file: the files equal the sources, mode 644, directories 755.
h1="$work/hooks-1"; seed_root "$h1"
run_hooks_step "$h1"
cmp "$(cl_out "$h1")" "$hooks_dir/claude-managed-settings.json" || fail "hooks step (1): Claude file differs from the source"
cmp "$(co_out "$h1")" "$hooks_dir/copilot-policy.json" || fail "hooks step (1): Copilot file differs from the source"
[[ $(stat -c %a "$(cl_out "$h1")") == 644 && $(stat -c %a "$(co_out "$h1")") == 644 ]] || fail "hooks step (1): file mode is not 644"
[[ $(stat -c %a "$h1/etc/claude-code/managed-settings.d") == 755 && $(stat -c %a "$h1/etc/github-copilot/policy.d") == 755 ]] \
  || fail "hooks step (1): directory mode is not 755"
# (2) token file and a custom listen address: env prefix for Claude, env field for Copilot, both still valid JSON.
h2="$work/hooks-2"; seed_root "$h2"
echo secret-token-value > "$h2/usr/local/etc/sysmon-mcp-hook.token"
printf 'SYSMON_TOKEN=secret-token-value\nSYSMON_LISTEN=unix:///run/sysmon/sysmon.sock\nSYSMON_HOOKS=1\n' > "$h2/usr/local/etc/sysmon-mcp.env"
run_hooks_step "$h2"
tokpath="$h2/usr/local/etc/sysmon-mcp-hook.token"
yq -p json -o json -e ".hooks.PreToolUse[0].hooks[0].command == \"SYSMON_TOKEN_FILE=$tokpath SYSMON_LISTEN=unix:///run/sysmon/sysmon.sock /usr/local/bin/sysmon-mcp --hook claude pre-tool-use\"" \
  "$(cl_out "$h2")" >/dev/null || fail "hooks step (2): Claude command lacks the env prefix"
yq -p json -o json -e ".hooks.preToolUse[0].env.SYSMON_TOKEN_FILE == \"$tokpath\" and .hooks.postToolUse[0].env.SYSMON_LISTEN == \"unix:///run/sysmon/sysmon.sock\" and .hooks.preToolUse[0].bash == \"/usr/local/bin/sysmon-mcp --hook copilot pre-tool-use\"" \
  "$(co_out "$h2")" >/dev/null || fail "hooks step (2): Copilot env field is wrong"
! grep -q secret-token-value "$(cl_out "$h2")" "$(co_out "$h2")" || fail "hooks step (2): the token value leaked into a hook config"
# (3) a SYSMON_LISTEN with shell metacharacters is ignored.
h3="$work/hooks-3"; seed_root "$h3"
printf 'SYSMON_LISTEN=tcp://x;touch /tmp/pwned\n' > "$h3/usr/local/etc/sysmon-mcp.env"
run_hooks_step "$h3"
cmp "$(cl_out "$h3")" "$hooks_dir/claude-managed-settings.json" || fail "hooks step (3): an unsafe SYSMON_LISTEN was used"
echo "ok: hooks step (run against temp roots)"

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
    if (name == "payload/hooks/" && mode == "drwxr-xr-x") next
    if (name == "payload/hooks/claude-managed-settings.json" && mode == "-rw-r--r--") next
    if (name == "payload/hooks/copilot-policy.json" && mode == "-rw-r--r--") next
    print
  }' "$work/listing")
[[ -z $bad ]] || fail "unexpected entries in the bundle image:"$'\n'"$bad"
for f in run.sh payload/ payload/sysmon-mcp payload/90_sysmon-mcp.yaml payload/hooks/ payload/hooks/claude-managed-settings.json payload/hooks/copilot-policy.json; do
  grep -q " ${f}\$" "$work/listing" || fail "missing ${f} in the bundle image"
done

mkdir "$work/x"
tar -xf "$work/image.tar" -C "$work/x" run.sh payload
cmp "$work/x/payload/90_sysmon-mcp.yaml" "$yaml" || fail "the yip file in the image differs from the repository copy"
for h in claude-managed-settings.json copilot-policy.json; do
  cmp "$work/x/payload/hooks/$h" "$hooks_dir/$h" || fail "the hook config $h in the image differs from deploy/hooks"
done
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
for h in claude-managed-settings.json copilot-policy.json; do
  cmp "$ra/usr/local/share/sysmon-mcp/hooks/$h" "$hooks_dir/$h" || fail "(a) installed hook config $h differs"
  expect_mode "$ra/usr/local/share/sysmon-mcp/hooks/$h" 644
done
expect_mode "$ra/usr/local/share/sysmon-mcp/hooks" 755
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
