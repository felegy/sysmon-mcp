#!/usr/bin/env bash
# Sets the .NET SDK version in global.json and both Dockerfiles, with the digests of the matching images, and the feature band that
# Dependabot may not enter, then updates the lock files.
# Usage: bump-sdk.sh 10.0.4NN [--new-band]     Needs curl and jq, and access to mcr.microsoft.com.
set -euo pipefail
new=${1:-}
[[ $new =~ ^([0-9]+\.[0-9]+)\.([0-9])[0-9]{2}$ ]] || { echo "usage: bump-sdk.sh X.Y.ZNN [--new-band]" >&2; exit 2; }
channel=${BASH_REMATCH[1]} band=${BASH_REMATCH[2]}
cd "$(git rev-parse --show-toplevel)"
old=$(sed -nE 's/.*"version": *"([0-9.]+)".*/\1/p' global.json | head -1)
[[ ${old%.*} == "$channel" ]] || { echo "$old to $new is another .NET version, not a servicing update; see the skill" >&2; exit 1; }
[[ ${old##*.} == "$band"* || ${2:-} == --new-band ]] || { echo "$new is in another feature band than $old; pass --new-band if that is intended" >&2; exit 1; }

json=${RELEASES_JSON:-}
if [[ -z $json ]]; then
  json=$(mktemp); trap 'rm -f "$json"' EXIT
  curl -fsSL "https://raw.githubusercontent.com/dotnet/core/main/release-notes/$channel/releases.json" -o "$json"
fi
runtime=$(jq -r --arg v "$new" '.releases[] | select(any(.sdks[]; .version == $v)) | .runtime.version' "$json")
[[ -n $runtime ]] || { echo "SDK $new is not in the release metadata" >&2; exit 1; }

digest() { # REPOSITORY TAG: the digest of the multi-arch index
  local d
  d=$(curl -fsSI -H 'Accept: application/vnd.docker.distribution.manifest.list.v2+json, application/vnd.oci.image.index.v1+json' \
    "${REGISTRY:-https://mcr.microsoft.com}/v2/$1/manifests/$2" | tr -d '\r' | sed -nE 's/^docker-content-digest: *(sha256:[0-9a-f]{64})$/\1/Ip')
  [[ -n $d ]] || { echo "no digest for $1:$2" >&2; return 1; }
  echo "$d"
}
# Both images exist before anything is changed.
sdk=$(digest dotnet/sdk "$new-noble-aot")
deps=$(digest dotnet/runtime-deps "$runtime-noble-chiseled")

sed -i -E "s/(\"version\": *\")${old//./\\.}\"/\1$new\"/" global.json
sed -i -E "s#^(FROM mcr\.microsoft\.com/dotnet/sdk:)[^ ]+#\1$new-noble-aot@$sdk#; s#^(FROM mcr\.microsoft\.com/dotnet/runtime-deps:)[^ ]+#\1$runtime-noble-chiseled@$deps#" \
  Dockerfile deploy/kairos-bundle/Dockerfile
sed -i -E "s/(versions: \[\">=)[0-9.]+(\"\])/\1$channel.$((band + 1))00\2/" .github/dependabot.yml
# No difference is fine: the versions may be committed already, for example on a branch of Dependabot.
git --no-pager diff -U0 -- global.json Dockerfile deploy/kairos-bundle/Dockerfile .github/dependabot.yml | grep '^[-+]' || echo "SDK $new is set already"
echo
bash .claude/skills/update-sdk/scripts/update-locks.sh || { echo "The versions are changed, the lock files are not: run update-locks.sh again" >&2; exit 1; }
