#!/usr/bin/env bash
# Manual memory pressure test for sysmon-mcp. Run it ON THE TARGET VM, never on a shared or development machine:
# it starts memory hogs in Docker containers until earlyoom (or the kernel) starts killing things.
#
#   tests/pressure.sh [--containers N] [--mb MIB] [--duration SECONDS] [--hooks] [--yes] [--dry-run] [--help]
#
# What it records (all lines are timestamped, in a log directory printed at the start):
#   - a modern subscriptions/listen SSE stream and a legacy GET SSE stream (push notifications),
#   - tools/call health sampled once per second (status and available RAM %),
#   - journalctl -u earlyoom -f, if this user can read the system journal (adm/systemd-journal group); otherwise
#     the kill lines come from the sysmon `earlyoom` tool at the end (the service can read the journal),
# and at the end a timeline: first warn/critical push, earlyoom kills, minimum RAM %, and whether
# sysmon-mcp survived (systemctl is-active, NRestarts). With --hooks it also runs the client hooks all the time (tests/hook-load.sh),
# says whether they did their job, and ends with exit code 1 if they did not.
#
# Environment: SYSMON_URL (default http://127.0.0.1:8765/mcp), SYSMON_TOKEN (sent as a Bearer token if set;
# never printed). Needs docker, curl and jq. Only containers labeled sysmon-pressure=1 by THIS run are removed.
set -uo pipefail

CONTAINERS=10
MB=900
DURATION=120
DRY=0
YES=0
HOOKS=0
URL=${SYSMON_URL:-http://127.0.0.1:8765/mcp}
MV=2026-07-28
IMAGE=ubuntu:24.04
LABEL=sysmon-pressure
HOOK_LOAD=$(dirname "${BASH_SOURCE[0]}")/hook-load.sh
RUN_ID="$(date +%s)-$$"

usage() {
  cat <<'USAGE'
usage: tests/pressure.sh [options]
  --containers N   number of memory hogs (default 10)
  --mb MIB         memory each hog holds, roughly, in MiB (default 900)
  --duration S     stop after S seconds (default 120); Ctrl-C stops early
  --hooks          also run the client hooks all the time and check what they do (see tests/hook-load.sh)
  --yes            do not ask for confirmation
  --dry-run        only print what would be done; touches nothing
  --help           this text
environment: SYSMON_URL (default http://127.0.0.1:8765/mcp), SYSMON_TOKEN (optional bearer token)
Run it manually on the target VM. It deliberately pushes the machine toward earlyoom kills.
USAGE
}

die() { echo "error: $*" >&2; exit 2; }
is_pos_int() { [[ $1 =~ ^[0-9]+$ ]] && ((10#$1 > 0)); }

while (($#)); do
  case $1 in
    --containers) [[ $# -ge 2 ]] || die "--containers needs a value"; CONTAINERS=$2; shift 2 ;;
    --mb)         [[ $# -ge 2 ]] || die "--mb needs a value"; MB=$2; shift 2 ;;
    --duration)   [[ $# -ge 2 ]] || die "--duration needs a value"; DURATION=$2; shift 2 ;;
    --hooks)      HOOKS=1; shift ;;
    --yes|-y)     YES=1; shift ;;
    --dry-run)    DRY=1; shift ;;
    --help|-h)    usage; exit 0 ;;
    *)            usage >&2; die "unknown argument '$1'" ;;
  esac
done
is_pos_int "$CONTAINERS" || die "--containers must be a positive integer"
is_pos_int "$MB" || die "--mb must be a positive integer"
is_pos_int "$DURATION" || die "--duration must be a positive integer"

# The hog: bash keeps a string of --mb MiB in memory, then sleeps. No python needed.
# - The data is base64 of /dev/urandom, so zram cannot compress it away (a run of one byte compresses ~1000x and
#   never fills swap, so earlyoom, which needs low RAM *and* low swap, would never act).
# - `: "${#x}"` after the sleep keeps the string referenced: bash execs the last command of `bash -c`, so with
#   `sleep` last the string would be freed and the hog would release its memory seconds after building it.
# While it is being built the peak is about twice the string (command substitution buffers it once more); the
# steady state is about --mb.
hog_cmd() { printf 'x=$(head -c %sK /dev/urandom | base64 -w0); sleep %s; : "${#x}"' "$((MB * 768))" "$((DURATION + 600))"; }

if ((DRY)); then
  echo "dry run: nothing is started, no request is sent"
  echo "target:        $URL (token: $([[ -n ${SYSMON_TOKEN:-} ]] && echo set || echo unset))"
  echo "hogs:          $CONTAINERS x ~${MB} MiB (~$((CONTAINERS * MB)) MiB in total) for ${DURATION}s"
  echo "prerequisites: docker, curl, jq; the server must answer a server/discover POST at the target"
  echo "would run:     curl -sN -X POST ... subscriptions/listen   -> <logdir>/listen-modern.log"
  echo "would run:     curl -sN -H 'Accept: text/event-stream' GET -> <logdir>/listen-legacy.log"
  echo "would run:     journalctl -u earlyoom -n 0 -f -o short-iso -> <logdir>/earlyoom.log (if readable)"
  for i in $(seq 1 "$CONTAINERS"); do
    echo "would run:     docker run -d --rm --name $LABEL-$i --label $LABEL=1 --label $LABEL-run=<run id> $IMAGE bash -c '$(hog_cmd)'"
  done
  echo "would sample:  tools/call health once per second -> <logdir>/health.log"
  ((!HOOKS)) || echo "would run:     $HOOK_LOAD --out <logdir>/hooks, until the hogs are removed"
  echo "would stop:    after ${DURATION}s or on Ctrl-C; docker rm -f only the containers labeled by this run"
  echo "would print:   first warn/critical push, earlyoom kill lines, min RAM %, systemctl is-active sysmon-mcp, NRestarts"
  exit 0
fi

# ---- prerequisites ----
for tool in docker curl jq; do command -v "$tool" >/dev/null || die "$tool is required"; done
((!HOOKS)) || [[ -f $HOOK_LOAD ]] || die "$HOOK_LOAD is missing: --hooks needs it next to this script"
AUTH=()
[[ -n ${SYSMON_TOKEN:-} ]] && AUTH=(-H "Authorization: Bearer $SYSMON_TOKEN")

META='"_meta":{"io.modelcontextprotocol/protocolVersion":"'$MV'","io.modelcontextprotocol/clientCapabilities":{}}'
mcp_post() { # METHOD PARAMS_WITHOUT_BRACES [NAME]: one modern POST, response body on stdout
  local method=$1 params=$2 name=${3:-}
  local -a h=(-H 'Content-Type: application/json' -H "MCP-Protocol-Version: $MV" -H "Mcp-Method: $method")
  [[ -n $name ]] && h+=(-H "Mcp-Name: $name")
  curl -s --max-time "${MCP_MAX_TIME:-5}" "${AUTH[@]}" "${h[@]}" \
    --data-binary "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"$method\",\"params\":{${params:+$params,}$META}}" "$URL"
}

mcp_post server/discover '' | jq -e '.result.supportedVersions' >/dev/null 2>&1 \
  || die "sysmon-mcp does not answer at $URL (is it running? is SYSMON_TOKEN right?)"
docker info >/dev/null 2>&1 || die "cannot talk to the docker daemon"
for i in $(seq 1 "$CONTAINERS"); do
  docker container inspect "$LABEL-$i" >/dev/null 2>&1 && die "a container named $LABEL-$i already exists; remove it first"
done

echo "About to start $CONTAINERS memory hogs of ~${MB} MiB (~$((CONTAINERS * MB)) MiB in total) for ${DURATION}s on THIS machine."
echo "earlyoom is expected to kill some of them. Run this only on the target VM."
if ((!YES)); then
  read -r -p "Continue? [y/N] " answer
  [[ $answer == [yY]* ]] || { echo "aborted"; exit 1; }
fi

LOGDIR=$(mktemp -d "${TMPDIR:-/tmp}/sysmon-pressure.XXXXXX")
BG=()
STARTED=()
STOP=0
HOOK_PID=""
START_TS=$(date -u +%Y-%m-%dT%H:%M:%S)

stamp() { while IFS= read -r line; do printf '%s %s\n' "$(date -u +%Y-%m-%dT%H:%M:%S.%3NZ)" "$line"; done; }

cleanup() {
  trap - EXIT INT TERM
  local p c
  for p in "${BG[@]:-}" "$HOOK_PID"; do [[ -n $p ]] && kill "$p" 2>/dev/null; done
  # Only containers this run created AND labeled.
  for c in "${STARTED[@]:-}"; do
    [[ -n $c ]] || continue
    if [[ $(docker inspect -f "{{index .Config.Labels \"$LABEL-run\"}}" "$c" 2>/dev/null) == "$RUN_ID" ]]; then
      docker rm -f "$c" >/dev/null 2>&1
    fi
  done
  wait 2>/dev/null
}
trap cleanup EXIT
trap 'STOP=1' INT TERM

# ---- streams ----
{
  curl -sN --max-time $((DURATION + 30)) "${AUTH[@]}" -H 'Content-Type: application/json' -H "MCP-Protocol-Version: $MV" \
    -H 'Mcp-Method: subscriptions/listen' \
    --data-binary "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"subscriptions/listen\",\"params\":{\"notifications\":{\"resourceSubscriptions\":[\"sysmon://health\"]},$META}}" \
    "$URL" | stamp >"$LOGDIR/listen-modern.log"
} 2>/dev/null &
BG+=("$!")
{
  curl -sN --max-time $((DURATION + 30)) "${AUTH[@]}" -H 'Accept: text/event-stream' "$URL" | stamp >"$LOGDIR/listen-legacy.log"
} 2>/dev/null &
BG+=("$!")

EARLYOOM_LOG=0
# journalctl exits 0 even when it hides the system journal from this user, so test for actual output.
if [[ -n $(journalctl -q -u earlyoom -n 1 --no-pager -o cat 2>/dev/null) ]]; then
  EARLYOOM_LOG=1
  { journalctl -u earlyoom -n 0 -f -o short-iso | stamp >"$LOGDIR/earlyoom.log"; } 2>/dev/null &
  BG+=("$!")
else
  echo "note: this user cannot read the earlyoom journal; kill lines will come from the sysmon earlyoom tool" >&2
fi
if ((HOOKS)); then
  # It ends when it is told to, after the last sample; the duration is only a safety net.
  bash "$HOOK_LOAD" --duration $((DURATION + 600)) --out "$LOGDIR/hooks" >"$LOGDIR/hooks.txt" 2>&1 &
  HOOK_PID=$!
fi
sleep 1
if [[ -n $HOOK_PID ]] && ! kill -0 "$HOOK_PID" 2>/dev/null; then die "the hooks cannot be run: $(cat "$LOGDIR/hooks.txt")"; fi

# ---- hogs ----
echo "logs: $LOGDIR"
echo "starting $CONTAINERS hogs..."
for i in $(seq 1 "$CONTAINERS"); do
  if docker run -d --rm --name "$LABEL-$i" --label "$LABEL=1" --label "$LABEL-run=$RUN_ID" "$IMAGE" bash -c "$(hog_cmd)" >/dev/null; then
    STARTED+=("$LABEL-$i")
  else
    echo "warning: could not start $LABEL-$i" >&2
  fi
done

# ---- sample health every second ----
echo "sampling for ${DURATION}s (Ctrl-C stops early)..."
t0=$SECONDS
while ((!STOP && SECONDS - t0 < DURATION)); do
  s=$(mcp_post tools/call '"name":"health","arguments":{"detail":true}' health \
    | jq -r '.result.structuredContent | "status=\(.status) fresh=\(.fresh_status) ram_avail_pct=\(.memory.ram_available_pct) swap_free_pct=\(.memory.swap_free_pct)"' 2>/dev/null) \
    || s=""
  printf '%s %s\n' "$(date -u +%Y-%m-%dT%H:%M:%S.%3NZ)" "${s:-status=unreachable}" >>"$LOGDIR/health.log"
  sleep 1
done
# The hooks get their last round while the hogs are still there.
HOOK_RC=0
if [[ -n $HOOK_PID ]]; then
  kill "$HOOK_PID" 2>/dev/null
  wait "$HOOK_PID"
  HOOK_RC=$?
  HOOK_PID=""
fi
RUNNING=0
for c in "${STARTED[@]:-}"; do
  [[ -n $c && -n $(docker ps -q --filter "name=^$c\$" 2>/dev/null) ]] && RUNNING=$((RUNNING + 1))
done

# ---- timeline ----
first() { # FILE PATTERN: first matching line, or "none"
  local f=$LOGDIR/$1
  [[ -f $f ]] && grep -m1 -E -- "$2" "$f" || echo "none"
}
echo
echo "================ timeline (started $START_TS UTC, logs in $LOGDIR) ================"
echo "first legacy push, warn:       $(first listen-legacy.log '"status":"warn"' | cut -c1-120)"
echo "first legacy push, critical:   $(first listen-legacy.log '"status":"critical"' | cut -c1-120)"
echo "first modern push (updated):   $(first listen-modern.log 'notifications/resources/updated' | cut -c1-120)"
echo "first health sample warn:      $(first health.log 'status=warn')"
echo "first health sample critical:  $(first health.log 'status=critical')"
echo "earlyoom kill lines:"
if ((EARLYOOM_LOG)); then
  grep -iE 'sending sig|killed|kill' "$LOGDIR/earlyoom.log" 2>/dev/null | head -20 || true
  [[ -f $LOGDIR/earlyoom.log ]] && grep -qiE 'sending sig|killed|kill' "$LOGDIR/earlyoom.log" || echo "  none"
else
  # The service reads the journal for us. The earlyoom tool returns a structured `kills` array (at, signal, pid, name,
  # rss_mib); `journal` says whether the journal could be read (following|read|unreadable). An older server has no
  # `journal` field; for it an empty `recent_log` means the journal could not be read.
  reply=$(MCP_MAX_TIME=15 mcp_post tools/call '"name":"earlyoom","arguments":{}' earlyoom | jq -c '.result.structuredContent // empty' 2>/dev/null || true)
  # "none" only when the tool answered AND the journal was readable (journal is following or read; without that
  # field, a non-empty recent_log). An empty reply, an error or an unreadable journal is "unavailable", not "no kills".
  unavailable=""
  if [[ -z $reply ]]; then
    unavailable="no structured reply: timeout, connection error or tool error"
  elif ! jq -e 'has("kills")' >/dev/null 2>&1 <<<"$reply"; then
    unavailable="reply has no kills array"
  elif jq -e 'has("journal")' >/dev/null 2>&1 <<<"$reply"; then
    journal=$(jq -r '.journal' <<<"$reply" 2>/dev/null)
    if [[ $journal != following && $journal != read ]]; then
      unavailable="the journal is $journal"
    fi
  elif [[ -z $(jq -r '.recent_log // empty' <<<"$reply" 2>/dev/null) ]]; then
    unavailable="the journal read returned no lines"
  fi
  if [[ -n $unavailable ]]; then
    echo "  unavailable (the sysmon earlyoom tool gave no usable answer: $unavailable)"
  else
    kills=$(jq -r '.kills[] | "\(.at // "?")  \(.signal // "?")  pid \(.pid // "?")  \(.name // "?")  \(.rss_mib // "?") MiB"' <<<"$reply" 2>/dev/null || true)
    if [[ -n $kills ]]; then
      echo "  (from the sysmon earlyoom tool: at, signal, pid, name, rss_mib)"
      printf '  %s\n' "${kills//$'\n'/$'\n'  }"
    else
      echo "  none (checked via the sysmon earlyoom tool)"
    fi
  fi
fi
min=$(grep -oE 'ram_avail_pct=[0-9.]+' "$LOGDIR/health.log" 2>/dev/null | cut -d= -f2 | sort -n | head -1)
echo "minimum available RAM:         ${min:-n/a} %"
echo "hogs still running:            $RUNNING of ${#STARTED[@]} (the rest were killed or exited)"
echo "health samples unreachable:    $(grep -c 'status=unreachable' "$LOGDIR/health.log" 2>/dev/null || true)"
if command -v systemctl >/dev/null; then
  echo "systemctl is-active sysmon-mcp: $(systemctl is-active sysmon-mcp 2>&1)"
  echo "NRestarts:                     $(systemctl show -p NRestarts --value sysmon-mcp 2>&1)"
fi
if ((HOOKS)); then
  echo "---------------- client hooks ----------------"
  cat "$LOGDIR/hooks.txt"
  # 1 is the script's own verdict; anything else means that it did not get to one, for example because it was killed too.
  ((HOOK_RC <= 1)) || echo "FAIL  the hook test ended with exit code $HOOK_RC, without a result"
fi
echo "=========================================================================="
exit "$((HOOK_RC != 0))"
