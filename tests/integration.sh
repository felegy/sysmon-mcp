#!/usr/bin/env bash
# Integration test of the published sysmon-mcp binary over TCP, a Unix socket and stdio.
#
#   tests/integration.sh [path-to-binary]
#
# Default binary: src/SysMon/bin/Release/net10.0/linux-x64/publish/sysmon-mcp
# Needs bash, curl and jq. Everything is bound to loopback or to a socket in a private temp directory; the servers
# are started and killed by this script. Exit status is non-zero if any check fails.
set -euo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
BIN=${1:-$ROOT/src/SysMon/bin/Release/net10.0/linux-x64/publish/sysmon-mcp}
[[ -x $BIN ]] || { echo "binary not found or not executable: $BIN" >&2; exit 2; }
command -v curl >/dev/null || { echo "curl is required" >&2; exit 2; }
command -v jq >/dev/null || { echo "jq is required" >&2; exit 2; }

TMP=$(mktemp -d)
PIDS=()
cleanup() {
  local p
  for p in "${PIDS[@]:-}"; do [[ -n $p ]] && kill "$p" 2>/dev/null || true; done
  wait 2>/dev/null || true
  rm -rf "$TMP"
}
trap cleanup EXIT

MV=2026-07-28
PASS=0
FAIL=0
CODE=000
BODY=
CURL=()
AUTH=()
URL=
TOKEN=

ok()  { PASS=$((PASS + 1)); printf 'PASS  %s\n' "$1"; }
bad() { FAIL=$((FAIL + 1)); printf 'FAIL  %s\n' "$1"; [[ -n ${2:-} ]] && printf '        %s\n' "${2:0:300}" || true; }

# expect NAME HTTP_CODE [JQ_FILTER]: checks $CODE and, when given, that the filter is truthy on $BODY.
expect() {
  local name=$1 want=$2 filter=${3:-}
  if [[ $CODE != "$want" ]]; then bad "$name" "http $CODE (want $want): $BODY"; return; fi
  if [[ -n $filter ]] && ! jq -e "$filter" >/dev/null 2>&1 <<<"$BODY"; then bad "$name" "filter '$filter' failed on: $BODY"; return; fi
  ok "$name"
}

modern_body() { # METHOD PARAMS_JSON [ID]
  jq -cn --arg m "$1" --argjson p "$2" --argjson id "${3:-1}" --arg v "${VERSION_OVERRIDE:-$MV}" \
    '{jsonrpc:"2.0",id:$id,method:$m,params:($p + {_meta:{"io.modelcontextprotocol/protocolVersion":$v,"io.modelcontextprotocol/clientCapabilities":{}}})}'
}

# post BODY [curl args...]: POST /mcp with the suite's auth header; sets CODE and BODY.
post() {
  local body=$1; shift
  CODE=$(curl -s -o "$TMP/body" -w '%{http_code}' --max-time 10 "${CURL[@]}" "${AUTH[@]}" "$@" --data-binary "$body" "$URL") || CODE=000
  BODY=$(<"$TMP/body")
}

mpost() { # METHOD PARAMS_JSON [MCP_NAME]
  local method=$1 params=$2 name=${3:-}
  local -a h=(-H 'Content-Type: application/json' -H "MCP-Protocol-Version: ${VERSION_OVERRIDE:-$MV}" -H "Mcp-Method: $method")
  [[ -n $name ]] && h+=(-H "Mcp-Name: $name")
  post "$(modern_body "$method" "$params")" "${h[@]}"
}

free_port() {
  local p
  for _ in $(seq 1 50); do
    p=$((20000 + RANDOM % 30000))
    if ! (exec 3<>"/dev/tcp/127.0.0.1/$p") 2>/dev/null; then echo "$p"; return; fi
  done
  echo "no free port found" >&2; exit 2
}

# The optional 4th argument pins SYSMON_THRESHOLDS. Every push (a status change) restarts the SSE keepalive idle
# timer, so the keepalive check needs a status that cannot leave ok because of ambient load on the runner.
start_server() { # NAME LISTEN TOKEN [THRESHOLDS]
  local name=$1 listen=$2 token=$3 thresholds=${4:-}
  env -u SYSMON_LOG_LEVEL -u SYSMON_SOCKET_MODE \
    SYSMON_THRESHOLDS="$thresholds" SYSMON_LISTEN="$listen" SYSMON_TOKEN="$token" SYSMON_INTERVAL_MS=200 \
    "$BIN" >"$TMP/$name.out" 2>"$TMP/$name.log" &
  LAST_PID=$!
  PIDS+=("$LAST_PID")
}

# Waits until the server answers at $URL. The failure detail is the tail of LOG (the server's own stderr; default
# $TMP/NAME.log). Returns 3, without reporting, if the server died because its port was taken and RETRY_OK is 1.
wait_ready() { # NAME PID [LOG] [RETRY_OK]
  local i name=$1 pid=$2 log=${3:-$TMP/$1.log} retry_ok=${4:-0}
  for i in $(seq 1 100); do
    if ! kill -0 "$pid" 2>/dev/null; then
      if [[ $retry_ok == 1 ]] && grep -qi 'address already in use' "$log" 2>/dev/null; then return 3; fi
      bad "$name: server started" "$(tail -3 "$log" 2>/dev/null)"
      return 1
    fi
    curl -s -o /dev/null --max-time 1 "${CURL[@]}" "$URL" && return 0
    sleep 0.1
  done
  bad "$name: server started" "not ready after 10 s: $(tail -3 "$log" 2>/dev/null)"
  return 1
}

# A free_port is only a guess: another process can take the port before the server binds it. start_ready picks a port
# into the variable PORTVAR, runs STARTFN PORT (it starts the server in the background, logs to $TMP/NAME.log and sets
# LAST_PID) and waits for it; if the server died with "address already in use" it tries again with a new port, up to
# 3 times. Sets URL for 127.0.0.1:PORT; returns wait_ready's status.
start_ready() { # NAME PORTVAR STARTFN
  local name=$1 var=$2 fn=$3 try port rc
  for try in 1 2 3; do
    port=$(free_port)
    printf -v "$var" %s "$port"
    URL="http://127.0.0.1:$port/mcp"
    "$fn" "$port"
    rc=0
    wait_ready "$name" "$LAST_PID" "$TMP/$name.log" $((try < 3 ? 1 : 0)) || rc=$?
    ((rc == 3)) || return "$rc"
    echo "      $name: port $port was taken, retrying" >&2
  done
}

# ---------------------------------------------------------------------------------------------------------------
# The HTTP suite: LABEL KEEPALIVE_SECONDS (0 = read only the ack). Uses CURL, URL, AUTH and TOKEN.
# ---------------------------------------------------------------------------------------------------------------
http_suite() {
  local label=$1 keepalive=$2

  mpost server/discover '{}'
  expect "$label: server/discover" 200 '.result.resultType == "complete" and (.result.supportedVersions | index("2026-07-28")) != null'

  mpost tools/list '{}'
  expect "$label: tools/list" 200 '(.result.tools | length) == 12 and (.result.tools | map(.name) | index("health")) != null and (.result.tools | map(.name) | index("events")) != null'

  mpost tools/call '{"name":"health","arguments":{}}' health
  expect "$label: tools/call health" 200 '.result.isError == false and (.result.structuredContent.status | IN("ok","warn","critical"))'

  mpost tools/call '{"name":"containers","arguments":{"limit":3,"sort":"cpu","detail":true}}' containers
  expect "$label: tools/call containers" 200 '.result.isError == false and (.result.structuredContent | has("containers_total") and (.rate_source | IN("monitor","sampled")) and (.rate_window_ms | type == "number") and (.containers | length) <= 3 and (.cgroup_version | . == null or . == 1 or . == 2))'

  mpost tools/call '{"name":"events","arguments":{"limit":5,"detail":true}}' events
  expect "$label: tools/call events" 200 '.result.isError == false and (.result.structuredContent | (.persistent | type == "boolean") and (.retention_s >= 86400) and (.events | type == "array") and (.dropped_total | type == "number"))'

  mpost tools/call '{"name":"describe","arguments":{"tool":"health"}}' describe
  expect "$label: tools/call describe" 200 '.result.isError == false and (.result.structuredContent.description | length) > 500'

  mpost resources/read '{"uri":"sysmon://health"}' sysmon://health
  expect "$label: resources/read" 200 '.result.contents[0].uri == "sysmon://health" and (.result.contents[0].text | fromjson | .status | IN("ok","warn","critical"))'

  # Header mismatch: Mcp-Method says tools/list, the body says server/discover.
  local body; body=$(modern_body server/discover '{}')
  post "$body" -H 'Content-Type: application/json' -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: tools/list'
  expect "$label: header mismatch -> 400/-32020" 400 '.error.code == -32020'

  VERSION_OVERRIDE=1999-01-01 mpost server/discover '{}'
  expect "$label: unsupported version -> 400/-32022" 400 '.error.code == -32022'

  mpost nope/nothing '{}'
  expect "$label: unknown method -> 404/-32601" 404 '.error.code == -32601'

  # Origin is rejected before anything else (also before the token check).
  post "$(modern_body server/discover '{}')" -H 'Content-Type: application/json' -H "MCP-Protocol-Version: $MV" \
    -H 'Mcp-Method: server/discover' -H 'Origin: http://evil.example'
  expect "$label: Origin -> 403" 403

  # A foreign Host (DNS rebinding) is rejected on TCP; a Unix socket does not check it by default.
  if [[ $URL != http://localhost/* ]]; then
    post "$(modern_body server/discover '{}')" -H 'Content-Type: application/json' -H "MCP-Protocol-Version: $MV" \
      -H 'Mcp-Method: server/discover' -H 'Host: evil.example'
    expect "$label: foreign Host -> 403" 403
  fi

  if [[ -n $TOKEN ]]; then
    CODE=$(curl -s -o "$TMP/body" -w '%{http_code}' --max-time 10 "${CURL[@]}" -H 'Content-Type: application/json' \
      -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: server/discover' --data-binary "$(modern_body server/discover '{}')" "$URL") || CODE=000
    BODY=$(<"$TMP/body")
    expect "$label: missing token -> 401" 401
    CODE=$(curl -s -o "$TMP/body" -w '%{http_code}' --max-time 10 "${CURL[@]}" -H 'Content-Type: application/json' \
      -H 'Authorization: Bearer definitely-not-the-token' -H "MCP-Protocol-Version: $MV" -H 'Mcp-Method: server/discover' \
      --data-binary "$(modern_body server/discover '{}')" "$URL") || CODE=000
    BODY=$(<"$TMP/body")
    expect "$label: wrong token -> 401" 401
  fi

  # Legacy: initialize, then tools/call.
  post '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"integration","version":"1"}}}' \
    -H 'Content-Type: application/json'
  expect "$label: legacy initialize" 200 '.result.protocolVersion == "2025-06-18" and .result.serverInfo.name == "sysmon"'
  post '{"jsonrpc":"2.0","method":"notifications/initialized"}' -H 'Content-Type: application/json' -H 'MCP-Protocol-Version: 2025-06-18'
  expect "$label: legacy initialized notification -> 202" 202
  post '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"health","arguments":{}}}' \
    -H 'Content-Type: application/json' -H 'MCP-Protocol-Version: 2025-06-18'
  expect "$label: legacy tools/call health" 200 '.result.isError == false and (.result.content[0].text | fromjson | .status | IN("ok","warn","critical"))'

  # Legacy GET stream: the first event is the current status.
  curl -sN --max-time 3 "${CURL[@]}" "${AUTH[@]}" -H 'Accept: text/event-stream' "$URL" >"$TMP/get.out" || true
  local first; first=$(grep -m1 '^data: ' "$TMP/get.out" | cut -c7- || true)
  if [[ -n $first ]] && jq -e '.method == "notifications/message" and (.params.data.status | IN("ok","warn","critical"))' >/dev/null 2>&1 <<<"$first"; then
    ok "$label: legacy GET stream sends the initial status"
  else
    bad "$label: legacy GET stream sends the initial status" "$(head -c 300 "$TMP/get.out")"
  fi

  # Modern listen: the ack first, then (optionally) a keepalive comment after 15 s.
  local max=2; ((keepalive > 0)) && max=$((keepalive + 2))
  local lbody; lbody=$(modern_body subscriptions/listen '{"notifications":{"resourceSubscriptions":["sysmon://health"]}}' 7)
  curl -sN --max-time "$max" "${CURL[@]}" "${AUTH[@]}" -H 'Content-Type: application/json' -H "MCP-Protocol-Version: $MV" \
    -H 'Mcp-Method: subscriptions/listen' --data-binary "$lbody" "$URL" >"$TMP/listen.out" || true
  first=$(grep -m1 '^data: ' "$TMP/listen.out" | cut -c7- || true)
  if [[ -n $first ]] && jq -e '.method == "notifications/subscriptions/acknowledged" and .params._meta["io.modelcontextprotocol/subscriptionId"] == 7 and (.params.notifications.resourceSubscriptions == ["sysmon://health"])' >/dev/null 2>&1 <<<"$first"; then
    ok "$label: subscriptions/listen sends the ack"
  else
    bad "$label: subscriptions/listen sends the ack" "$(head -c 300 "$TMP/listen.out")"
  fi
  if ((keepalive > 0)); then
    if grep -qx ':' "$TMP/listen.out"; then ok "$label: subscriptions/listen sends a keepalive after ${keepalive}s"
    else bad "$label: subscriptions/listen sends a keepalive after ${keepalive}s" "$(head -c 300 "$TMP/listen.out")"; fi
  fi
}

stop_and_check() { # NAME PID [SOCKET]
  local name=$1 pid=$2 sock=${3:-} i
  kill -TERM "$pid" 2>/dev/null || true
  for i in $(seq 1 50); do kill -0 "$pid" 2>/dev/null || break; sleep 0.1; done
  if kill -0 "$pid" 2>/dev/null; then
    bad "$name: stops on SIGTERM" "still running after 5 s"
    kill -KILL "$pid" 2>/dev/null || true
  else
    local rc=0; wait "$pid" 2>/dev/null || rc=$?
    if ((rc == 0)); then ok "$name: stops on SIGTERM with exit 0"; else bad "$name: stops on SIGTERM with exit 0" "exit code $rc"; fi
  fi
  if [[ -n $sock ]]; then
    if [[ ! -e $sock ]]; then ok "$name: socket file removed on shutdown"; else bad "$name: socket file removed on shutdown"; fi
  fi
  if [[ -n $TOKEN ]] && grep -qF -- "$TOKEN" "$TMP/$name.log" "$TMP/$name.out" 2>/dev/null; then
    bad "$name: the token never appears in the server output"
  elif [[ -n $TOKEN ]]; then
    ok "$name: the token never appears in the server output"
  fi
  if grep -q 'msg=request' "$TMP/$name.log"; then ok "$name: requests are logged to stderr"; else bad "$name: requests are logged to stderr"; fi
}

# ---------------------------------------------------------------------------------------------------------------
# 1. TCP, no token (includes the 17 s keepalive check)
# ---------------------------------------------------------------------------------------------------------------
CURL=(); AUTH=(); TOKEN=
# Pinned so that the status stays ok: warn/critical only below 1% free RAM or disk, never on swap, PSI, IO or inodes.
PINNED=ram_warn=1,ram_crit=0,swap_warn=0,psi_some_warn=100,psi_full_crit=100,io_full_warn=100,disk_warn=1,disk_crit=0,inode_warn=0
start_tcp() { start_server tcp "tcp://127.0.0.1:$1" "" "$PINNED"; }
if start_ready tcp PORT start_tcp; then
  http_suite tcp 15
  stop_and_check tcp "$LAST_PID"
fi

# ---------------------------------------------------------------------------------------------------------------
# 2. Unix socket, no token
# ---------------------------------------------------------------------------------------------------------------
SOCK="$TMP/run/sysmon.sock"
mkdir -m 0750 "$TMP/run"
URL="http://localhost/mcp"; CURL=(--unix-socket "$SOCK"); AUTH=(); TOKEN=
start_server unix "unix://$SOCK" ""
if wait_ready unix "$LAST_PID"; then
  http_suite unix 0
  if [[ $(stat -c %a "$SOCK") == 660 ]]; then ok "unix: socket mode is 660"; else bad "unix: socket mode is 660" "$(stat -c %a "$SOCK")"; fi
  stop_and_check unix "$LAST_PID" "$SOCK"
fi

# ---------------------------------------------------------------------------------------------------------------
# 3. TCP with a random bearer token (the token is never printed)
# ---------------------------------------------------------------------------------------------------------------
TOKEN=$(head -c 24 /dev/urandom | base64 | tr -d '/+=\n')
CURL=(); AUTH=(-H "Authorization: Bearer $TOKEN")
start_token() { start_server token "tcp://127.0.0.1:$1" "$TOKEN"; }
if start_ready token PORT start_token; then
  http_suite token 0
  stop_and_check token "$LAST_PID"
fi
TOKEN=

# ---------------------------------------------------------------------------------------------------------------
# 4. stdio: pipe sessions through the binary (stdin EOF ends it)
# ---------------------------------------------------------------------------------------------------------------
run_stdio() { env -u SYSMON_LISTEN -u SYSMON_TOKEN -u SYSMON_THRESHOLDS -u SYSMON_LOG_LEVEL timeout 20 "$BIN" 2>"$TMP/stdio.log"; }

modern_out=$(printf '%s\n' "$(modern_body server/discover '{}' 11)" "$(modern_body tools/call '{"name":"health","arguments":{}}' 12)" | run_stdio) || true
if [[ $(wc -l <<<"$modern_out") == 2 ]] \
  && jq -e '.id == 11 and (.result.supportedVersions | length) >= 1' >/dev/null 2>&1 <<<"$(sed -n 1p <<<"$modern_out")" \
  && jq -e '.id == 12 and .result.isError == false' >/dev/null 2>&1 <<<"$(sed -n 2p <<<"$modern_out")"; then
  ok "stdio: modern discover and tools/call"
else
  bad "stdio: modern discover and tools/call" "$modern_out"
fi

legacy_out=$(printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"integration","version":"1"}}}' \
  '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"health","arguments":{}}}' | run_stdio) || true
# A legacy session also gets a status push when the host is not ok (IO pressure and disk now count): keep responses only.
legacy_out=$(jq -c 'select(has("id"))' <<<"$legacy_out")
if [[ $(wc -l <<<"$legacy_out") == 2 ]] \
  && jq -e '.id == 1 and .result.protocolVersion == "2025-06-18"' >/dev/null 2>&1 <<<"$(sed -n 1p <<<"$legacy_out")" \
  && jq -e '.id == 2 and (.result.content[0].text | fromjson | .status | IN("ok","warn","critical"))' >/dev/null 2>&1 <<<"$(sed -n 2p <<<"$legacy_out")"; then
  ok "stdio: legacy initialize and tools/call"
else
  bad "stdio: legacy initialize and tools/call" "$legacy_out"
fi

if [[ -s $TMP/stdio.log ]] && ! grep -q '^{' "$TMP/stdio.log"; then ok "stdio: logs go to stderr only"; else bad "stdio: logs go to stderr only"; fi

# ---------------------------------------------------------------------------------------------------------------
# 5. sd_notify: READY=1 arrives on NOTIFY_SOCKET once the HTTP listener is up (needs socat)
# ---------------------------------------------------------------------------------------------------------------
if command -v socat >/dev/null; then
  socat -u "UNIX-RECV:$TMP/notify" - >"$TMP/notify.out" 2>/dev/null &
  PIDS+=("$!")
  for _ in $(seq 1 50); do [[ -S $TMP/notify ]] && break; sleep 0.1; done
  for try in 1 2 3; do # a taken port (see start_ready) shows as "address already in use" in the server's log
    PORT=$(free_port)
    env -u SYSMON_THRESHOLDS -u SYSMON_LOG_LEVEL -u SYSMON_SOCKET_MODE -u SYSMON_TOKEN NOTIFY_SOCKET="$TMP/notify" \
      "$BIN" --http "tcp://127.0.0.1:$PORT" >"$TMP/notify-server.out" 2>"$TMP/notify-server.log" &
    NPID=$!
    PIDS+=("$NPID")
    for _ in $(seq 1 100); do grep -q 'READY=1' "$TMP/notify.out" && break; kill -0 "$NPID" 2>/dev/null || break; sleep 0.1; done
    grep -qi 'address already in use' "$TMP/notify-server.log" || break
  done
  if grep -q 'READY=1' "$TMP/notify.out"; then ok "sd_notify: READY=1 received on NOTIFY_SOCKET"; else bad "sd_notify: READY=1 received on NOTIFY_SOCKET" "$(cat "$TMP/notify.out") $(tail -3 "$TMP/notify-server.log")"; fi
  kill -TERM "$NPID" 2>/dev/null || true
  for _ in $(seq 1 50); do grep -q 'STOPPING=1' "$TMP/notify.out" && break; sleep 0.1; done
  if grep -q 'STOPPING=1' "$TMP/notify.out"; then ok "sd_notify: STOPPING=1 received on SIGTERM"; else bad "sd_notify: STOPPING=1 received on SIGTERM" "$(cat "$TMP/notify.out")"; fi
else
  echo "SKIP  sd_notify (socat not installed)"
fi

# ---------------------------------------------------------------------------------------------------------------
# 6. Client hooks: --hook against a server with forced thresholds (critical at once), then with the server stopped
# ---------------------------------------------------------------------------------------------------------------
CURL=()
AUTH=()
start_hook() { start_server hook "tcp://127.0.0.1:$1" "" "ram_warn=99,ram_crit=98"; }
start_ready hook HPORT start_hook && HOOK_UP=1 || HOOK_UP=0
HPID=$LAST_PID
if ((HOOK_UP)); then
  mkdir -p -m 700 "$TMP/xdg"
  hook() { # CLIENT EVENT STDIN: stdout in $HOOK_OUT, exit code in $HOOK_RC
    HOOK_RC=0
    HOOK_OUT=$(printf '%s' "$3" | env -u SYSMON_TOKEN -u SYSMON_TOKEN_FILE XDG_RUNTIME_DIR="$TMP/xdg" \
      SYSMON_LISTEN="tcp://127.0.0.1:$HPORT" SYSMON_HOOK_TIMEOUT_MS=2000 "$BIN" --hook "$1" "$2" 2>"$TMP/hook.err") || HOOK_RC=$?
  }
  # The status needs a few samples to settle on critical.
  for _ in $(seq 1 30); do
    hook claude pre-tool-use '{"hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"docker run x"}}'
    [[ $HOOK_OUT == *deny* ]] && break
    sleep 0.2
  done
  if ((HOOK_RC == 0)) && jq -e '.hookSpecificOutput | .hookEventName == "PreToolUse" and .permissionDecision == "deny" and (.permissionDecisionReason | length > 0)' >/dev/null 2>&1 <<<"$HOOK_OUT"; then
    ok "hook: claude pre-tool-use denies 'docker run x' at critical"
  else
    bad "hook: claude pre-tool-use denies 'docker run x' at critical" "rc=$HOOK_RC out=$HOOK_OUT err=$(cat "$TMP/hook.err")"
  fi

  hook claude pre-tool-use '{"hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}'
  if ((HOOK_RC == 0)) && jq -e '.hookSpecificOutput | .hookEventName == "PreToolUse" and (.additionalContext | contains("critical")) and (has("permissionDecision") | not)' >/dev/null 2>&1 <<<"$HOOK_OUT"; then
    ok "hook: claude pre-tool-use gives context for 'ls' at critical"
  else
    bad "hook: claude pre-tool-use gives context for 'ls' at critical" "rc=$HOOK_RC out=$HOOK_OUT"
  fi

  hook copilot pre-tool-use '{"toolName":"bash","toolArgs":"{\"command\":\"docker run x\"}"}'
  if ((HOOK_RC == 0)) && jq -e '.permissionDecision == "deny"' >/dev/null 2>&1 <<<"$HOOK_OUT"; then
    ok "hook: copilot pre-tool-use denies 'docker run x' at critical"
  else
    bad "hook: copilot pre-tool-use denies 'docker run x' at critical" "rc=$HOOK_RC out=$HOOK_OUT"
  fi

  # Post hook against a server whose status is ok: health only, no earlyoom call (it reads the journal), so the
  # output is empty and the hook is fast. Thresholds are loosened so the host's own load does not matter.
  kill "$HPID" 2>/dev/null || true
  wait "$HPID" 2>/dev/null || true
  start_hookok() { start_server hookok "tcp://127.0.0.1:$1" "" "ram_warn=2,ram_crit=1,swap_warn=1,psi_some_warn=100,psi_full_crit=100,io_full_warn=100,disk_warn=2,disk_crit=1,inode_warn=1"; }
  start_ready hookok OPORT start_hookok && HOOKOK_UP=1 || HOOKOK_UP=0
  OKPID=$LAST_PID
  if ((HOOKOK_UP)); then
    sleep 1
    hook() { # CLIENT EVENT STDIN, against the ok server
      HOOK_RC=0
      HOOK_OUT=$(printf '%s' "$3" | env -u SYSMON_TOKEN -u SYSMON_TOKEN_FILE XDG_RUNTIME_DIR="$TMP/xdg-ok" \
        SYSMON_LISTEN="tcp://127.0.0.1:$OPORT" "$BIN" --hook "$1" "$2" 2>"$TMP/hook.err") || HOOK_RC=$?
    }
    mkdir -p -m 700 "$TMP/xdg-ok"
    hook claude pre-tool-use '{"hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}'
    if [[ -n $HOOK_OUT ]]; then
      echo "SKIP  hook: post-tool-use with ok health (host status is not ok: $HOOK_OUT)"
    else
      for evt_client in claude copilot; do
        if [[ $evt_client == claude ]]; then
          post='{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"make"}}'
        else
          post='{"toolName":"bash","toolArgs":"{\"command\":\"make\"}"}'
        fi
        t0=$(date +%s%N)
        hook "$evt_client" post-tool-use "$post"
        ms=$((($(date +%s%N) - t0) / 1000000))
        echo "      hook $evt_client post-tool-use, ok health: ${ms} ms"
        if ((HOOK_RC == 0)) && [[ -z $HOOK_OUT && ! -s $TMP/hook.err ]] && ((ms < 500)); then
          ok "hook: $evt_client post-tool-use with ok health -> empty output, fast (no earlyoom call)"
        else
          bad "hook: $evt_client post-tool-use with ok health -> empty output, fast (no earlyoom call)" "rc=$HOOK_RC out=$HOOK_OUT ms=$ms err=$(cat "$TMP/hook.err")"
        fi
      done
    fi
  fi

  hook() { # CLIENT EVENT STDIN: stdout in $HOOK_OUT, exit code in $HOOK_RC (the server is stopped below)
    HOOK_RC=0
    HOOK_OUT=$(printf '%s' "$3" | env -u SYSMON_TOKEN -u SYSMON_TOKEN_FILE XDG_RUNTIME_DIR="$TMP/xdg" \
      SYSMON_LISTEN="tcp://127.0.0.1:$HPORT" SYSMON_HOOK_TIMEOUT_MS=2000 "$BIN" --hook "$1" "$2" 2>"$TMP/hook.err") || HOOK_RC=$?
  }
  hook claude pre-tool-use '{"hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"docker run x"}}'
  if ((HOOK_RC == 0)) && [[ -z $HOOK_OUT && -s $TMP/hook.err ]]; then
    ok "hook: server stopped -> empty output, exit 0, one line on stderr"
  else
    bad "hook: server stopped -> empty output, exit 0, one line on stderr" "rc=$HOOK_RC out=$HOOK_OUT"
  fi
fi

# ---------------------------------------------------------------------------------------------------------------
# GC budget (issue #57): top_memory_processes in a loop must not let the resident set grow with the garbage. The binary
# bakes a 4 MiB gen0 budget cap (System.GC.Gen0MaxBudget); on the VM the GC otherwise picks a budget of about 135 MiB.
# Run A uses no GC variable at all (what a unit or a manual run gets). Run B emulates such a host by forcing a 128 MiB
# gen0 budget with DOTNET_GCgen0size (hex, no 0x): without the baked cap this run reaches about 142 MiB. Both run at
# the same time. Measured: about 18 MiB (A) and 18 MiB (B); the limit has a wide margin and still catches the 142 MiB.
# ---------------------------------------------------------------------------------------------------------------
echo
echo "== GC budget =="
GC_SECONDS=20
GC_LIMIT_MIB=40

gc_start() { # NAME PORT [ENV=VALUE...]: the server, with the suite's usual settings plus the given variables
  local name=$1 port=$2; shift 2
  env -u SYSMON_LOG_LEVEL -u SYSMON_SOCKET_MODE -u DOTNET_GCgen0size -u DOTNET_GCgen0MaxBudget -u DOTNET_GCHeapHardLimit \
    -u DOTNET_GCConserveMemory -u DOTNET_gcConcurrent "$@" \
    SYSMON_THRESHOLDS= SYSMON_LISTEN="tcp://127.0.0.1:$port" SYSMON_INTERVAL_MS=200 \
    "$BIN" >"$TMP/$name.out" 2>"$TMP/$name.log" &
  LAST_PID=$!
  PIDS+=("$LAST_PID")
}

gc_hammer() { # PORT SECONDS: top_memory_processes calls back to back; prints the number of calls
  local body n=0 end=$((SECONDS + $2))
  body=$(modern_body tools/call '{"name":"top_memory_processes","arguments":{}}')
  while ((SECONDS < end)); do
    curl -s -o /dev/null --max-time 5 -H 'Content-Type: application/json' -H "MCP-Protocol-Version: $MV" \
      -H 'Mcp-Method: tools/call' -H 'Mcp-Name: top_memory_processes' --data-binary "$body" "http://127.0.0.1:$1/mcp" || true
    n=$((n + 1))
  done
  echo "$n"
}

vm_mib() { awk -v k="$1:" '$1 == k { print int($2 / 1024) }' "/proc/$2/status"; }

CURL=(); AUTH=()
start_gc_a() { gc_start gc-a "$1"; }
start_gc_b() { gc_start gc-b "$1" DOTNET_GCgen0size=8000000; }
GA_UP=0; GB_UP=0
start_ready gc-a GAPORT start_gc_a || GA_UP=$?
GAPID=$LAST_PID
start_ready gc-b GBPORT start_gc_b || GB_UP=$?
GBPID=$LAST_PID
if ((GA_UP == 0 && GB_UP == 0)); then
  gc_hammer "$GAPORT" "$GC_SECONDS" >"$TMP/gc-a.calls" &
  HAMMER_A=$!
  gc_hammer "$GBPORT" "$GC_SECONDS" >"$TMP/gc-b.calls" &
  HAMMER_B=$!
  wait "$HAMMER_A" "$HAMMER_B" || true
  for run in a b; do
    pid=GAPID; [[ $run == b ]] && pid=GBPID
    rss=$(vm_mib VmRSS "${!pid}"); hwm=$(vm_mib VmHWM "${!pid}")
    echo "      gc run $run: ${GC_SECONDS} s, $(<"$TMP/gc-$run.calls") calls, VmRSS ${rss:-?} MiB, VmHWM ${hwm:-?} MiB (limit $GC_LIMIT_MIB MiB)"
    if [[ -n $rss && -n $hwm ]] && ((hwm < GC_LIMIT_MIB)); then
      ok "gc budget: run $run (top_memory_processes loop) keeps VmHWM under $GC_LIMIT_MIB MiB"
    else
      bad "gc budget: run $run (top_memory_processes loop) keeps VmHWM under $GC_LIMIT_MIB MiB" "VmRSS=${rss:-?} VmHWM=${hwm:-?} MiB"
    fi
  done
  # The health tool reports the same figure (server_rss_peak_mib is VmHWM, so it cannot be below the hwm read above).
  URL="http://127.0.0.1:$GAPORT/mcp"
  mpost tools/call '{"name":"health","arguments":{"detail":true}}' health
  expect "gc budget: health reports server_rss_mib and server_rss_peak_mib" 200 \
    '.result.structuredContent | (.server_rss_mib > 0) and (.server_rss_peak_mib >= .server_rss_mib) and (.server_rss_peak_mib < 40)'
  mpost tools/call '{"name":"peaks","arguments":{"window_s":60}}' peaks
  expect "gc budget: peaks reports max_server_rss_mib" 200 '.result.structuredContent.max_server_rss_mib > 0'
fi
# Large requests (#178): this server has no memory limit that the runtime could see, as in the systemd unit, which allows
# 128 MiB. v0.11.6 sent a long uri back in the error, six bytes for each "<", and reached 182 to 209 MiB here (now 39 to 59).
GC_LARGE_MIB=96
start_big() { gc_start big "$1"; }
big_hammer() { # COUNT: posts big.json, 100 at a time; prints the number of answers per status
  curl -Zs --parallel-immediate --parallel-max 100 --max-time 20 -o /dev/null -w '%{http_code}\n' -H 'Content-Type: application/json' \
    --data-binary "@$TMP/big.json" "http://127.0.0.1:$BIGPORT/mcp?[1-$1]" | sort | uniq -c | tr -s ' \n' ' '
}
if start_ready big BIGPORT start_big; then
  BIGPID=$LAST_PID
  printf '{"jsonrpc":"2.0","id":1,"method":"resources/read","params":{"uri":"%s"}}' "$(head -c 60000 /dev/zero | tr '\0' '<')" >"$TMP/big.json"
  codes=$(big_hammer 3000)
  hwm=$(vm_mib VmHWM "$BIGPID" 2>/dev/null)
  echo "      3000 requests of 60 KB, 100 at a time:${codes% }, VmHWM ${hwm:-?} MiB (limit $GC_LARGE_MIB MiB)"
  if [[ -n $hwm ]] && ((hwm < GC_LARGE_MIB)); then
    ok "large requests keep VmHWM under $GC_LARGE_MIB MiB"
  else
    bad "large requests keep VmHWM under $GC_LARGE_MIB MiB" "VmHWM=${hwm:-?} MiB"
  fi
  head -c 1000000 /dev/zero >"$TMP/big.json"
  codes=$(big_hammer 200)
  if [[ $codes == " 200 413 " ]]; then ok "requests of 1 MB get 413"; else bad "requests of 1 MB get 413" "answers:$codes"; fi
  kill "$BIGPID" 2>/dev/null || true
fi
# Wait for these two only: earlier background jobs (the sd_notify listener, other servers) live until the cleanup trap.
for p in "$GAPID" "$GBPID"; do kill "$p" 2>/dev/null || true; done
wait "$GAPID" "$GBPID" 2>/dev/null || true

# ---------------------------------------------------------------------------------------------------------------
# Watched cgroups (SYSMON_WATCH_CGROUPS): health.watched is [] by default; with the cgroup2 root watched it reports the
# root present. Skipped without cgroup v2.
# ---------------------------------------------------------------------------------------------------------------
CURL=(); AUTH=()
start_w1() {
  env -u SYSMON_WATCH_CGROUPS -u SYSMON_LOG_LEVEL SYSMON_LISTEN="tcp://127.0.0.1:$1" SYSMON_INTERVAL_MS=200 "$BIN" >"$TMP/w1.out" 2>"$TMP/w1.log" &
  LAST_PID=$!; PIDS+=("$LAST_PID")
}
start_ready w1 WPORT start_w1 && W1_UP=1 || W1_UP=0
W1PID=$LAST_PID
if ((W1_UP)); then
  mpost tools/call '{"name":"health","arguments":{"detail":true}}' health
  expect "watched: health.watched is an empty array by default" 200 '.result.structuredContent.watched == []'
  mpost tools/call '{"name":"peaks","arguments":{}}' peaks
  expect "watched: peaks.watched is an empty array by default" 200 '.result.structuredContent.watched == []'
fi
kill "$W1PID" 2>/dev/null || true
wait "$W1PID" 2>/dev/null || true

if [[ -f /sys/fs/cgroup/cgroup.controllers ]]; then
  start_w2() {
    env -u SYSMON_LOG_LEVEL SYSMON_WATCH_CGROUPS="/,/no.such.slice/x,foo.service" SYSMON_LISTEN="tcp://127.0.0.1:$1" SYSMON_INTERVAL_MS=200 "$BIN" >"$TMP/w2.out" 2>"$TMP/w2.log" &
    LAST_PID=$!; PIDS+=("$LAST_PID")
  }
  start_ready w2 WPORT start_w2 && W2_UP=1 || W2_UP=0
  W2PID=$LAST_PID
  if ((W2_UP)); then
    mpost tools/call '{"name":"health","arguments":{"detail":true}}' health
    expect "watched: the cgroup2 root is present, a missing path is not, a bad item is dropped" 200 \
      '.result.structuredContent.watched | (length == 2) and (.[0].cgroup == "/") and (.[0].present == true) and (.[1].present == false) and (.[1].working_set_mib == null)'
  fi
  grep -q "foo.service" "$TMP/w2.log" && ok "watched: the rejected item is logged once at startup" || bad "watched: the rejected item is logged once at startup" "$(tail -3 "$TMP/w2.log")"
  kill "$W2PID" 2>/dev/null || true
  wait "$W2PID" 2>/dev/null || true
else
  echo "SKIP  watched: no cgroup v2 at /sys/fs/cgroup"
fi

# ---------------------------------------------------------------------------------------------------------------
# Programs and the port of others: a journalctl in the working directory never runs; a second server cannot share the port.
echo
echo "== Isolation =="
mkdir -p "$TMP/project"
for p in journalctl systemctl; do printf '#!/bin/sh\necho %s >> "%s/planted"\n' "$p" "$TMP" > "$TMP/project/$p"; chmod +x "$TMP/project/$p"; done
ABSBIN=$(realpath "$BIN")
(cd "$TMP/project"
  { jq -cn '{jsonrpc:"2.0",id:1,method:"initialize",params:{protocolVersion:"2025-06-18",capabilities:{},clientInfo:{name:"it",version:"1"}}}'
    jq -cn '{jsonrpc:"2.0",id:2,method:"tools/call",params:{name:"earlyoom",arguments:{}}}'
    sleep 1; } | env -u SYSMON_LISTEN PATH="$TMP/project:$PATH" timeout 20 "$ABSBIN" >"$TMP/planted.out" 2>/dev/null) || true
if grep -q '"id":2' "$TMP/planted.out" && [[ ! -e $TMP/planted ]]; then ok "programs in the working directory or PATH are not run"
else bad "programs in the working directory or PATH are not run" "$(cat "$TMP/planted" 2>/dev/null) $(head -c 200 "$TMP/planted.out")"; fi

start_p1() { SYSMON_LISTEN="tcp://127.0.0.1:$1" "$BIN" >/dev/null 2>"$TMP/p1.log" & LAST_PID=$!; PIDS+=("$LAST_PID"); }
if start_ready p1 P1PORT start_p1; then
  rc=0; SYSMON_LISTEN="tcp://127.0.0.1:$P1PORT" timeout 5 "$BIN" >/dev/null 2>&1 || rc=$?
  ((rc == 1)) && ok "a second server on the same port exits 1" || bad "a second server on the same port exits 1" "rc=$rc"
fi

# ---------------------------------------------------------------------------------------------------------------
# The usage text: --help is not an error, and the text names every SYSMON_ variable that the configuration guide lists.
echo
echo "== Usage text =="
rc=0; timeout 5 "$BIN" --help >"$TMP/help.out" 2>"$TMP/help.err" </dev/null || rc=$?
if ((rc == 0)) && grep -q '^usage: sysmon-mcp' "$TMP/help.out" && [[ ! -s $TMP/help.err ]]; then ok "--help prints the usage text on stdout and exits 0"
else bad "--help prints the usage text on stdout and exits 0" "rc=$rc stderr: $(head -c 200 "$TMP/help.err")"; fi

# verify-release.sh runs this script without the repository around it.
if [[ -f $ROOT/docs/configuration.md ]]; then
  sed -n 's/^| `\(SYSMON_[A-Z_]*\)` |.*/\1/p' "$ROOT/docs/configuration.md" | sort -u >"$TMP/vars.docs"
  { grep -oE 'SYSMON_[A-Z_]+' "$TMP/help.out" || true; } | sort -u >"$TMP/vars.usage"
  missing=$(comm -23 "$TMP/vars.docs" "$TMP/vars.usage" | paste -sd' ')
  if [[ -s $TMP/vars.docs && -z $missing ]]; then ok "the usage text lists every variable of docs/configuration.md"
  else bad "the usage text lists every variable of docs/configuration.md" "missing: ${missing:-no variables found in the guide}"; fi
else
  echo "SKIP  usage text: no docs/configuration.md next to the script"
fi

# ---------------------------------------------------------------------------------------------------------------
echo
echo "Summary: $PASS passed, $FAIL failed"
((FAIL == 0))
