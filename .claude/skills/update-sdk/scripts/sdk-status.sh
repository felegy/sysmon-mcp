#!/usr/bin/env bash
# Shows the pinned .NET SDK, whether all pins agree, and what is newer. Changes nothing. Needs curl and jq.
# Exit code: 0 up to date, 1 the pins disagree, 3 an update is available, 2 usage or download error.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
pin=$(sed -nE 's/.*"version": *"([0-9.]+)".*/\1/p' global.json | head -1)
[[ $pin =~ ^([0-9]+\.[0-9]+)\.([0-9])[0-9]{2}$ ]] || { echo "no exact SDK version in global.json" >&2; exit 1; }
channel=${BASH_REMATCH[1]} band=${BASH_REMATCH[2]}
json=${RELEASES_JSON:-}
if [[ -z $json ]]; then
  json=$(mktemp); trap 'rm -f "$json"' EXIT
  curl -fsSL "https://raw.githubusercontent.com/dotnet/core/main/release-notes/$channel/releases.json" -o "$json" || exit 2
fi

runtime=$(jq -r --arg v "$pin" '.releases[] | select(any(.sdks[]; .version == $v)) | .runtime.version' "$json")
[[ -n $runtime ]] || { echo "SDK $pin is not in the release metadata" >&2; exit 2; }
echo "pinned:   SDK $pin, runtime $runtime"

bad=0
grep -q '"rollForward": *"disable"' global.json || { echo "MISMATCH  global.json: rollForward is not disable"; bad=1; }
for f in Dockerfile deploy/kairos-bundle/Dockerfile; do
  grep -qE "^FROM mcr\.microsoft\.com/dotnet/sdk:${pin//./\\.}-[a-z-]+@sha256:[0-9a-f]{64} " "$f" || { echo "MISMATCH  $f: SDK image is not $pin with a digest"; bad=1; }
done
[[ $(grep -h '^FROM .*dotnet/sdk:' Dockerfile deploy/kairos-bundle/Dockerfile | sort -u | wc -l) == 1 ]] || { echo "MISMATCH  the two Dockerfiles use different SDK images"; bad=1; }
grep -qE "^FROM mcr\.microsoft\.com/dotnet/runtime-deps:${runtime//./\\.}-[a-z-]+@sha256:[0-9a-f]{64} " Dockerfile || { echo "MISMATCH  Dockerfile: runtime-deps image is not $runtime with a digest"; bad=1; }
lock=$(jq -r '.dependencies[]["Microsoft.DotNet.ILCompiler"].resolved' src/SysMon/packages.lock.json | sort -u)
[[ $lock == "$runtime" ]] || { echo "MISMATCH  src/SysMon/packages.lock.json: compiler ${lock:-missing}, not $runtime (update-locks.sh)"; bad=1; }
pinned=$(sed -nE 's/.*<PackageDownloadPin Include="[^|"]+\|([^|"]+)\|.*/\1/p' src/SysMon/PackageDownloads.targets | sort -u)
[[ $pinned == "$runtime" ]] || { echo "MISMATCH  src/SysMon/PackageDownloads.targets: ${pinned:-nothing}, not $runtime (update-locks.sh)"; bad=1; }
limits=$(sed -nE 's/.*versions: \[">=([0-9.]+)"\].*/\1/p' .github/dependabot.yml | sort | uniq -c | awk '{ print $1 "x" $2 }')
[[ $limits == "2x$channel.$((band + 1))00" ]] || { echo "MISMATCH  .github/dependabot.yml: the SDK and the images must both ignore >=$channel.$((band + 1))00"; bad=1; }
((bad)) || echo "pins:     global.json, both Dockerfiles, the lock file and the download hashes agree"
echo "support:  $(jq -r '."support-phase" + ", ends " + ."eol-date"' "$json")"

# Releases are listed newest first; everything before the one with the pinned SDK is newer.
newer=$(jq -c --arg v "$pin" '[.releases | .[:([.[] | any(.sdks[]; .version == $v)] | index(true))][]]' "$json")
inband=$(jq -r --arg p "$channel.$band" '[.[].sdks[].version | select(startswith($p))] | first // empty' <<<"$newer")
latest=$(jq -r '."latest-sdk"' "$json")
[[ $latest == "$channel.$band"* || $latest == "$pin" ]] || echo "band:     a newer feature band exists: $latest"
if [[ -z $inband ]]; then echo "update:   none in this feature band"; exit $((bad)); fi
echo "update:   $inband"
jq -r '.[] | "          \(."release-version") (\(."release-date")): " + ([."cve-list"[]? | ."cve-id"] | if length == 0 then "no CVE listed" else join(", ") end)' <<<"$newer"
((bad)) && exit 1
exit 3
