#!/usr/bin/env bash
# Compares two published sysmon-mcp binaries on this machine, for example before and after an SDK update.
# Usage: compare-binaries.sh OLD NEW     Uses a private server on loopback. Needs curl and strings.
set -euo pipefail
[[ $# == 2 && -x $1 && -x $2 ]] || { echo "usage: compare-binaries.sh OLD NEW" >&2; exit 2; }
tmp=$(mktemp -d); pid=
trap '[[ -z $pid ]] || kill "$pid" 2>/dev/null || true; rm -rf "$tmp"' EXIT
url=http://127.0.0.1:$((20000 + RANDOM % 12000))
echo '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"top_memory_processes","arguments":{}}}' > "$tmp/call"
echo '{"session_id":"cmp","tool_name":"Bash","tool_input":{"command":"ls"}}' > "$tmp/hook"
for _ in $(seq 1000); do
  printf 'url="%s/mcp"\nheader="Content-Type: application/json"\ndata-binary="@%s"\noutput="/dev/null"\nfail\nnext\n' "$url" "$tmp/call"
done | sed '$d' > "$tmp/calls"

mib() { awk -v k="$1:" '$1 == k { printf "%.1f", $2 / 1024 }' "/proc/$pid/status"; }
hook_ms() { # the median of 41 runs
  local s
  for _ in $(seq 41); do
    s=$(date +%s%N)
    SYSMON_LISTEN=${url/http/tcp} "$1" --hook claude pre-tool-use < "$tmp/hook" >/dev/null 2>&1
    echo $(($(date +%s%N) - s))
  done | sort -n | awk 'NR == 21 { printf "%.1f", $1 / 1e6 }'
}

for bin in "$1" "$2"; do
  env -u SYSMON_TOKEN SYSMON_LISTEN="${url/http/tcp}" SYSMON_LOG_LEVEL=error "$bin" --http & pid=$!
  sleep 5
  idle=$(mib VmRSS)
  hook=$(hook_ms "$bin") # before the calls: many closed connections in /proc/net/tcp slow the hook down
  curl -s -K "$tmp/calls" || { echo "the calls failed" >&2; exit 1; }
  echo "$("$bin" --version)"
  echo "  .NET runtime inside: $(strings -a "$bin" | grep -oE '\b[0-9]+\.[0-9]+\.[0-9]+\+[0-9a-f]{40}\b' | grep -v "$("$bin" --version | sed 's/.*+//')" | sort -u | cut -d+ -f1 | paste -sd' ')"
  echo "  size $(stat -c %s "$bin") bytes; RSS idle $idle MiB, after 1000 calls $(mib VmRSS) MiB, peak $(mib VmHWM) MiB; hook $hook ms"
  kill "$pid"; wait "$pid" 2>/dev/null || true; pid=
done
