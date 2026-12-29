#!/usr/bin/env bash
# Shows what users lose or gain with a new version: compares what docs/compatibility.md promises in two published binaries.
# Usage: compare-surface.sh OLD NEW     OLD is a release such as 0.11.5, which is downloaded, or a binary like NEW.
# Exit code: 0 nothing is lost, 1 something is, 2 any error. Uses private servers on loopback. Needs curl and jq.
set -Eeuo pipefail
trap 'echo "failed in line $LINENO" >&2; exit 2' ERR
die() { echo "$*" >&2; exit 2; }
[[ $# == 2 ]] || die "usage: compare-surface.sh OLD NEW"
old=$1 new=$2 pid=
tmp=$(mktemp -d); trap '[[ -z $pid ]] || kill "$pid" 2>/dev/null || true; rm -rf "$tmp"' EXIT

if [[ $old =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]]; then
  case $(uname -m) in x86_64) arch=x64 ;; aarch64) arch=arm64 ;; *) die "unsupported architecture" ;; esac
  name=sysmon-mcp-$old-linux-$arch base=https://github.com/felegy/sysmon-mcp/releases/download/v$old
  (cd "$tmp" && curl -fsSLO "$base/$name.tar.gz" && curl -fsSLO "$base/SHA256SUMS" &&
    sha256sum --quiet -c --ignore-missing SHA256SUMS && tar -xzf "$name.tar.gz") || die "cannot get release $old"
  old=$tmp/$name/sysmon-mcp
fi
[[ -f $old && -x $old && -f $new && -x $new ]] || die "not a program: $old or $new"
old=$(realpath "$old") new=$(realpath "$new")

# A binary does not list its thresholds, so the names come from docs/health.md: of this checkout and of the old release, whose tarball
# has it next to the binary. The hook files that users have installed are there too.
docs=("$(dirname "$0")/../../../../docs/health.md") hooks=() files=$(dirname "$old")
if [[ -d $files/deploy/hooks && -f $files/docs/health.md ]]; then
  docs+=("$files/docs/health.md")
  mapfile -t hooks < <(jq -r '.. | objects | .command? // .bash? // empty' "$files"/deploy/hooks/*.json | sort -u)
  ((${#hooks[@]})) || die "no commands found in $files/deploy/hooks"
else
  echo "not compared, because $files is not an unpacked release: hook files, thresholds that docs/health.md does not name any more"
fi
mapfile -t thresholds < <(sed -nE 's/^\| .([a-z_]+). \| [0-9].*/\1/p' "${docs[@]}" | sort -u)
((${#thresholds[@]})) || die "no thresholds found in docs/health.md"

# Turns the schemas of tools/list into lines "name TAB property". Names: tool, tool(argument), tool.field, tool.list[].field
cat > "$tmp/schemas.jq" <<'EOF_JQ'
def types: if has("anyOf") then [.anyOf[] | types[]] elif (.type | type) == "array" then .type else [.type // "any"] end;
def values: (.enum // [] | .[] | select(. != null)), (.anyOf // [] | .[] | values);
def properties: "type \(types - ["null"] | join(" or "))", "value \(values)", (select(types | index("null") | not) | "never null");
# An argument may accept more than before, so each accepted type is a line of its own. A number includes the integers.
def accepts: types | if index("any") then ["array", "boolean", "integer", "null", "number", "object", "string"] else . end
  | if index("number") then . + ["integer"] else . end | unique[] | "accepts \(.)";
def fields($path):
  (.required // []) as $always
  | (.anyOf // [] | .[] | fields($path)),
    (.properties // {} | to_entries[] | .key as $key | "\($path).\($key)" as $name | .value
      | "\($name)\t\(properties, (select($always | index($key)) | "always there"))",
        fields($name), (.items // {} | fields("\($name)[]")));
.result.tools[] | .name as $tool
| "\($tool)\texists",
  (.inputSchema | (.required // []) as $needed | .properties // {} | to_entries[] | .key as $key | .value
    | "\($tool)(\($key))\t\(accepts, "value \(values)", (select($needed | index($key) | not) | "optional"),
        (to_entries[] | select(.key | IN("default", "minimum", "maximum")) | "\(.key) \(.value)"))"),
  (.outputSchema // {} | fields($tool))
EOF_JQ

port=$((20000 + RANDOM % 12000))
rpc() { # METHOD PARAMS [MCP VERSION]
  curl -s --max-time 5 "http://127.0.0.1:$port/mcp" -H 'Content-Type: application/json' -H "MCP-Protocol-Version: ${3:-2025-06-18}" \
    -d '{"jsonrpc":"2.0","id":1,"method":"'"$1"'","params":'"$2"'}'
}

collect() { # BIN: prints what users of this version can rely on
  local bin=$1 critical=ram_warn=100,ram_crit=99.99 text code=0 item
  # Both servers use the same event file, so the second one has to read what the first one wrote.
  env -i SYSMON_LISTEN="tcp://127.0.0.1:$port" SYSMON_STATE_DIR="$tmp" SYSMON_LOG_LEVEL=error SYSMON_THRESHOLDS=$critical \
    "$bin" --http & pid=$!
  for _ in $(seq 100); do
    if rpc ping '{}' >/dev/null; then break; fi
    kill -0 "$pid" 2>/dev/null || die "$bin --http does not start"
    sleep 0.1
  done
  rpc tools/list '{}' | jq -r -f "$tmp/schemas.jq"
  rpc resources/list '{}' | jq -r '.result.resources[] | "\(.uri)\texists"'
  rpc ping '{}' 1999-01-01 | jq -r '.error.data.supported[] | "MCP version \(.)\texists"'

  { "$bin" --help 2>&1 || true; } | grep -oE -- '--[a-z-]+|(SYSMON|STATE)_[A-Z_]+' | sort -u | sed 's/$/\texists/'
  text=$(env -i SYSMON_THRESHOLDS="$(printf '%s=50,' "${thresholds[@]}")$critical" "$bin" --check 2>&1 >/dev/null) || code=$?
  printf 'exit code of --check at critical\tvalue %s\n' $code
  for item in "${thresholds[@]}"; do [[ $text == *"'$item': unknown key"* ]] || printf 'threshold %s\texists\n' "$item"; done
  code=0; "$bin" --no-such-option >/dev/null 2>&1 || code=$?
  printf 'exit code of a wrong argument\tvalue %s\n' $code
  for item in "${hooks[@]}"; do # with the default settings, not with those of this machine
    text=${item//\/usr\/local\/bin\/sysmon-mcp/\"\$0\"}
    if text=$(XDG_RUNTIME_DIR=$tmp sh -c "${text//\/etc\/sysmon-mcp-hook.env/$tmp\/none}" "$bin" </dev/null 2>&1) &&
      [[ $text != *"expected --hook"* ]]; then printf 'hook file command %s\texists\n' "${item##*/bin/}"; fi
  done

  rpc tools/call '{"name":"events","arguments":{"detail":true,"limit":500}}' | jq '.result.structuredContent.events // []' > "$tmp/events"
  [[ -f $tmp/events.old ]] || cp "$tmp/events" "$tmp/events.old"
  [[ ! -s $tmp/events.jsonl ]] || printf 'events.jsonl\texists\n'
  jq -r --slurpfile now "$tmp/events" '.[] | select(. as $e | any($now[0][]; contains($e))) | "events.jsonl\told \(.kind) events"' \
    "$tmp/events.old"
  kill "$pid"; wait "$pid" || true; pid=
}

collect "$old" > "$tmp/old.tsv"
collect "$new" > "$tmp/new.tsv"
echo "old: $("$old" --version)"
echo "new: $("$new" --version)"
awk -F '\t' '
  # A new argument that is needed breaks every call that worked before.
  function needed(name, tool) { tool = name; return sub(/\(.*/, "", tool) && (tool in old) && !((name "\toptional") in is) }
  # A lost tool or list is one line, not one for each of its fields.
  function inside(name, set) { while (sub(/(\.[^.[]*|\([^)]*\)|\[\])$/, "", name)) if (name in set) return 1; return 0 }
  FNR == 1 { file++ }
  { split($2, p, " "); limit = (p[1] ~ /^(default|minimum|maximum)$/) }
  file == 1 { old[$1]; if (limit) before[$1 ": " p[1]] = p[2]; else was[$0]; next }
  { new[$1]; if (limit) after[$1 ": " p[1]] = p[2]; else is[$0] }
  END {
    for (n in old) if (!(n in new)) lost[n]
    for (n in new) if (!(n in old)) added[n]
    for (n in lost) if (!inside(n, lost)) print "1 LOST     " n
    for (l in was) if (!(l in is)) { split(l, f, "\t"); if (f[1] in new) print "1 LOST     " f[1] ": " f[2] }
    for (n in before) if (n in after && before[n] != after[n]) print "2 CHANGED  " n " " before[n] " -> " after[n]
    for (n in added) if (needed(n)) print "1 LOST     " n ": new and required, so calls without it fail"
      else if (!inside(n, added)) print "3 NEW      " n
    for (l in is) if (!(l in was)) { split(l, f, "\t"); if (f[1] in old && f[2] ~ /^(type|value|accepts) /) print "3 NEW      " f[1] ": " f[2] }
  }' "$tmp/old.tsv" "$tmp/new.tsv" | sort | cut -c3- | tee "$tmp/result"
if grep -q '^LOST' "$tmp/result"; then echo "=> breaking"; exit 1; fi
echo "=> nothing is lost"
