#!/usr/bin/env bash
# Downloads a published release and checks it on this machine. Usage: verify-release.sh X.Y.Z
# Changes nothing outside a temporary directory. Needs curl, tar, git, jq; run it inside the repository.
set -euo pipefail
v=${1:-}
[[ $v =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] || { echo "usage: verify-release.sh X.Y.Z" >&2; exit 2; }
root=$(git rev-parse --show-toplevel)
case $(uname -m) in x86_64) arch=x64 ;; aarch64) arch=arm64 ;; *) echo "unsupported architecture" >&2; exit 2 ;; esac
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
base=https://github.com/felegy/sysmon-mcp/releases/download/v$v
name=sysmon-mcp-$v-linux-$arch

git -C "$root" fetch -q origin "refs/tags/v$v:refs/tags/v$v"
commit=$(git -C "$root" rev-parse "v$v^{commit}")
cd "$tmp"
curl -fsSLO "$base/SHA256SUMS"
for a in x64 arm64; do curl -fsSLO "$base/sysmon-mcp-$v-linux-$a.tar.gz"; done
sha256sum -c SHA256SUMS
tar -xzf "$name.tar.gz"

printed=$("$name/sysmon-mcp" --version)
[[ $printed == "sysmon-mcp $v+$commit" ]] || { echo "FAIL: --version prints '$printed', want 'sysmon-mcp $v+$commit'" >&2; exit 1; }
echo "ok: $printed"

# The tarball holds the documentation and deploy files of the tag.
git -C "$root" archive "v$v" README.md LICENSE docs deploy | tar -x -C "$tmp" --one-top-level=tag
for d in README.md LICENSE deploy; do diff -r "tag/$d" "$name/$d"; done
for f in tag/docs/*.md tag/docs/*.html; do cmp "$f" "$name/docs/${f##*/}"; done
echo "ok: files match the tag"

git -C "$root" show "v$v:tests/integration.sh" > integration.sh
bash integration.sh "$tmp/$name/sysmon-mcp" | grep -E '^(FAIL|SKIP|Summary)'
