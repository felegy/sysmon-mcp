#!/usr/bin/env bash
# Sets the version in the csproj and in every pinned install command. Usage: bump-version.sh X.Y.Z
set -euo pipefail
new=${1:-}
[[ $new =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] || { echo "usage: bump-version.sh X.Y.Z[-suffix]" >&2; exit 2; }
cd "$(git rev-parse --show-toplevel)"
proj=src/SysMon/SysMon.csproj
old=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$proj")
[[ -n $old ]] || { echo "no <Version> in $proj" >&2; exit 1; }
[[ $old != "$new" ]] || { echo "the version is already $new" >&2; exit 1; }
o=${old//./\\.}
docs=(README.md docs/deployment.md deploy/kairos-bundle/README.md)
badge=docs/badges/release.svg

sed -i "s:<Version>$o</Version>:<Version>$new</Version>:" "$proj"
# Only the install forms, so that history such as "measured with 0.10.0" stays.
sed -i -E "s#(ghcr\.io/felegy/sysmon-mcp(-bundle)?:)$o\b#\1$new#g; s#^(VERSION=)$o\b#\1$new#" "${docs[@]}"

# The release badge is a file of the repository, because the services that draw one are not always available.
sed -i "s#\bv$o\b#v$new#g" "$badge"

for f in "${docs[@]}" "$badge"; do
  grep -qF "$new" "$f" || { echo "nothing was changed in $f: is its pinned version not $old?" >&2; exit 1; }
done
git --no-pager diff -U0 -- "$proj" "${docs[@]}" "$badge" | grep '^[-+]'
echo
echo "Other mentions of $old, to be checked by hand:"
git grep -nF "$old" -- ':!.claude' || echo "none"
