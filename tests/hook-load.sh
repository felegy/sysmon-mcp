#!/usr/bin/env bash
# Runs the client hooks against a running service and says whether they did their job. It makes no load itself:
# tests/pressure.sh --hooks runs it while the memory fills up. The heavy command is only text for the hook; nothing is started.
#
#   tests/hook-load.sh [--duration SECONDS] [--out DIR]     SIGTERM or Ctrl-C ends it early, with a report
#   tests/hook-load.sh --report DIR                         only the report of an earlier run
#
# Every round calls the pre hook (with `docker run`) and the post hook of Claude Code and Copilot CLI, one after the other,
# then waits 2 s. The status comes from health samples of its own, once per second.
#
# Environment: SYSMON_URL (default http://127.0.0.1:8765/mcp), SYSMON_TOKEN (never printed), SYSMON_BIN (default
# /usr/local/bin/sysmon-mcp). With the default URL the hooks run as installed, with --config /etc/sysmon-mcp-hook.env, so a token
# comes from the file named there. With another URL they get the address and the token from the environment.
# Exit code: 0 all good, 1 a check failed, 2 any error. Needs bash 5, curl and jq.
set -uo pipefail
export LC_ALL=C

DURATION=60 OUT="" REPORT=0
URL=${SYSMON_URL:-http://127.0.0.1:8765/mcp}
BIN=${SYSMON_BIN:-/usr/local/bin/sysmon-mcp}
CONFIG=/etc/sysmon-mcp-hook.env
LIMIT_MS=15000 # the clients stop waiting for a hook then: the timeout in deploy/hooks

die() { echo "error: $*" >&2; exit 2; }
while (($#)); do
  case $1 in
    --duration) [[ ${2:-} =~ ^[1-9][0-9]*$ ]] || die "--duration must be a positive integer"; DURATION=$2; shift 2 ;;
    --out)      [[ -n ${2:-} ]] || die "--out needs a directory"; OUT=$2; shift 2 ;;
    --report)   [[ -f ${2:-}/hooks.tsv ]] || die "--report needs the directory of an earlier run"; OUT=$2 REPORT=1; shift 2 ;;
    *)          die "unknown argument '$1' (see the head of this file)" ;;
  esac
done

check() { # STATUS TEXT
  printf '%-5s %s\n' "$1" "$2"
  if [[ $1 == FAIL ]]; then FAILED=1; fi
}

# hooks.tsv: start ms, end ms, client, pre|post, exit code, deny|context|none, pids of the explained kills, message on stderr
# health.tsv: ms, status or "unreachable"    kills.tsv: pid, one line per kill    restarts: before and after
report() {
  local FAILED=0 calls refused edge slow slow_what broken before after killed line
  # At critical means: critical in the last sample before the call and in the first one after it. A sample without an answer
  # says nothing about the status, so it is skipped: a hook that fails then has still let a command through at critical.
  read -r calls refused edge < <(awk -F '\t' '
    NR == FNR { if ($2 != "unreachable") { t[++n] = $1; s[n] = $2 } next }
    $4 == "pre" {
      while (i < n && t[i + 1] <= $1) i++
      for (j = i + 1; j <= n && t[j] < $2; j++) if (s[j] != "critical") break
      a = i && s[i] == "critical"; b = j <= n && s[j] == "critical"
      if (a && b) { calls++; if ($6 == "deny") refused++ } else if (a || b) edge++
    }
    END { print calls + 0, refused + 0, edge + 0 }' "$OUT/health.tsv" "$OUT/hooks.tsv")
  read -r slow slow_what < <(awk -F '\t' '$2 - $1 >= m { m = $2 - $1; w = $3 "/" $4 } END { print m + 0, w }' "$OUT/hooks.tsv")
  broken=$(awk -F '\t' '$5 != 0' "$OUT/hooks.tsv" | wc -l)

  echo "hook calls:  $(wc -l <"$OUT/hooks.tsv"), slowest per hook: $(awk -F '\t' '
    { k = $3 "/" $4; d = $2 - $1; if (d > m[k]) m[k] = d } END { for (k in m) print k " " m[k] " ms" }' "$OUT/hooks.tsv" | sort | paste -sd, | sed 's/,/, /g')"
  echo "health:      $(awk -F '\t' '{ n[$2]++ } END { for (k in n) print k " " n[k] }' "$OUT/health.tsv" | sort | paste -sd, | sed 's/,/, /g') (samples)"
  echo "messages:    $(awk -F '\t' '$8 != "" { n[$4 " hook: " $8]++ } END { for (k in n) print n[k] " x " k }' "$OUT/hooks.tsv" | sort -rn | head -5 | paste -sd'|' | sed 's/|/ | /g')"

  if ((calls == 0)); then
    check FAIL "no heavy command was tried at critical, so nothing is shown about refusals"
  elif ((refused < calls)); then
    check FAIL "$((calls - refused)) of $calls heavy commands got through at critical"
  else
    check ok "all $calls heavy commands at critical were refused"
  fi
  if ((edge)); then echo "      ($edge more while the status changed to or from critical: not judged)"; fi

  if ((slow >= LIMIT_MS)); then check FAIL "the slowest hook took $slow ms ($slow_what); the clients wait $LIMIT_MS ms"
  else check ok "the slowest hook took $slow ms ($slow_what)"; fi
  if ((broken)); then check FAIL "$broken hooks did not end with exit code 0 (124: stopped after 30 s, 137 or 143: killed)"; fi

  # A process can be killed twice (SIGTERM, then SIGKILL), and each may be explained.
  killed=$(sort -u "$OUT/kills.tsv" 2>/dev/null | wc -l)
  if [[ ! -f $OUT/kills.tsv ]]; then
    check FAIL "the events tool did not answer, so the kills are unknown"
  elif ((killed == 0)); then
    check n/a "nothing was killed, so nothing is shown about explanations"
  else
    line=$(awk -F '\t' '
      NR == FNR { kills[$1]++; next }
      $4 == "post" { k = split($7, p, ","); for (i = 1; i <= k; i++) said[$3, p[i]]++ }
      END {
        split("claude copilot", c, " ")
        for (pid in kills) for (i = 1; i <= 2; i++) {
          n = said[c[i], pid] + 0
          if (n == 0) print c[i] " never explained pid " pid
          else if (n > kills[pid]) print c[i] " explained pid " pid " " n " times"
        }
      }' "$OUT/kills.tsv" "$OUT/hooks.tsv" | sort | paste -sd';' | sed 's/;/; /g')
    if [[ -n $line ]]; then check FAIL "$line"; else check ok "each of the $killed killed processes was explained, and not repeated, to both clients"; fi
  fi

  read -r before after <"$OUT/restarts"
  if ! [[ $before =~ ^[0-9]+$ && $after =~ ^[0-9]+$ ]]; then check n/a "restarts of the service are unknown: no unit sysmon-mcp"
  elif ((after != before)); then check FAIL "the service was restarted $((after - before)) times"
  else check ok "the service was not restarted"; fi
  return "$FAILED"
}

if ((REPORT)); then report; exit; fi

((BASH_VERSINFO[0] >= 5)) || die "bash 5 is required"
for tool in curl jq timeout; do command -v "$tool" >/dev/null || die "$tool is required"; done
[[ -x $BIN ]] || die "$BIN is not a program (set SYSMON_BIN)"
[[ -n $OUT ]] || OUT=$(mktemp -d "${TMPDIR:-/tmp}/sysmon-hook-load.XXXXXX")
mkdir -p "$OUT" && [[ ! -e $OUT/hooks.tsv ]] || die "$OUT has the results of another run"

AUTH=()
[[ -z ${SYSMON_TOKEN:-} ]] || AUTH=(-H "Authorization: Bearer $SYSMON_TOKEN")
HOOK_ENV=() HOOK_ARGS=(--config "$CONFIG")
if [[ $URL != http://127.0.0.1:8765/mcp ]]; then
  [[ $URL =~ ^http://([^/]+)/mcp$ ]] || die "SYSMON_URL must look like http://HOST:PORT/mcp"
  HOOK_ENV=(SYSMON_LISTEN="tcp://${BASH_REMATCH[1]}" XDG_RUNTIME_DIR="$OUT") HOOK_ARGS=()
fi

call() { # TOOL ARGUMENTS: the structured result
  curl -s --max-time 5 "${AUTH[@]}" -H 'Content-Type: application/json' -H 'MCP-Protocol-Version: 2025-06-18' "$URL" \
    -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"'"$1"'","arguments":'"$2"'}}' | jq -ce '.result.structuredContent' 2>/dev/null
}
restarts() { systemctl show -p NRestarts --value sysmon-mcp 2>/dev/null | grep -E '^[0-9]+$' || echo unknown; }
now() { NOW=${EPOCHREALTIME/./}; NOW=${NOW::-3}; } # ms, without a new process

call health '{}' >/dev/null || die "sysmon-mcp does not answer at $URL (is it running? is SYSMON_TOKEN right?)"

STOP=0 SAMPLER="" SESSION="hook-load-$$-$RANDOM"
trap 'STOP=1' INT TERM
trap '[[ -z $SAMPLER ]] || kill "$SAMPLER" 2>/dev/null' EXIT
before=$(restarts)
now; begin=$NOW
: >"$OUT/hooks.tsv"

sample() {
  local status
  status=$(call health '{}' | jq -r .status 2>/dev/null) || status=""
  now; printf '%s\t%s\n' "$NOW" "${status:-unreachable}" >>"$OUT/health.tsv"
}
sample
(trap - INT TERM EXIT; while sleep 1; do sample; done) &
SAMPLER=$!

declare -A INPUT=(
  [claude/pre]='{"session_id":"'$SESSION'","hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"docker run --rm hello-world"}}'
  [claude/post]='{"session_id":"'$SESSION'","hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}'
  [copilot/pre]='{"sessionId":"'$SESSION'","toolName":"bash","toolArgs":"{\"command\":\"docker run --rm hello-world\"}"}'
  [copilot/post]='{"sessionId":"'$SESSION'","toolName":"bash","toolArgs":"{\"command\":\"ls\"}"}'
)
hook() { # CLIENT pre|post
  local out rc=0 start kind=none pids="" rest err=""
  now; start=$NOW
  out=$(env "${HOOK_ENV[@]}" timeout 30 "$BIN" --hook "$1" "$2-tool-use" "${HOOK_ARGS[@]}" <<<"${INPUT[$1/$2]}" 2>"$OUT/stderr") || rc=$?
  now
  if [[ $out == *'"permissionDecision":"deny"'* ]]; then kind=deny; elif [[ -n $out ]]; then kind=context; fi
  rest=$out
  while [[ $rest =~ \(pid\ ([0-9]+) ]]; do pids+=${pids:+,}${BASH_REMATCH[1]}; rest=${rest#*"${BASH_REMATCH[0]}"}; done
  read -r err <"$OUT/stderr" || true
  printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$start" "$NOW" "$1" "$2" "$rc" "$kind" "$pids" "${err//$'\t'/ }" >>"$OUT/hooks.tsv"
  [[ -z $out ]] || printf '%s %s %s %s\n' "$start" "$1" "$2" "$out" >>"$OUT/output.log"
}
round() { hook claude pre; hook claude post; hook copilot pre; hook copilot post; }

echo "hook results: $OUT"
end=$((SECONDS + DURATION))
while ((!STOP && SECONDS < end)); do
  round
  sleep 2
done
# The kills are read before the last round, so that each of them had its chance to be explained.
now
for _ in 1 2 3; do
  if events=$(call events '{"kind":"kill","limit":500,"window_s":'$(((NOW - begin) / 1000 + 1))'}'); then
    jq -r '.events[].kill.pid' <<<"$events" >"$OUT/kills.tsv"
    break
  fi
  sleep 1
done
round
sleep 1.5 # one more health sample after the last call
echo "$before $(restarts)" >"$OUT/restarts"
kill "$SAMPLER" 2>/dev/null; wait "$SAMPLER" 2>/dev/null; SAMPLER=""
report
