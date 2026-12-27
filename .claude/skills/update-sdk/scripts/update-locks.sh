#!/usr/bin/env bash
# Writes both packages.lock.json files and the hashes in src/SysMon/PackageDownloads.targets, with the SDK that global.json pins.
# Uses that SDK if it is installed, otherwise the SDK image of the Dockerfile. Downloads everything again, so nothing
# comes from the local package cache. Usage: update-locks.sh
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../../../.."
targets=src/SysMon/PackageDownloads.targets project=src/SysMon/SysMon.csproj
pin=$(sed -nE 's/.*"version": *"([0-9.]+)".*/\1/p' global.json | head -1)
if [[ $(dotnet --version 2>/dev/null || true) != "$pin" ]]; then
  if [[ -n ${IN_SDK_IMAGE:-} ]] || ! command -v docker >/dev/null; then
    echo "SDK $pin is needed: install it (docs/development.md) or Docker" >&2; exit 1
  fi
  exec docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e IN_SDK_IMAGE=1 -v "$PWD:/src" -w /src \
    "$(sed -n 's/^FROM \(.*\) AS build$/\1/p' Dockerfile)" bash .claude/skills/update-sdk/scripts/update-locks.sh
fi

tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
export NUGET_PACKAGES=$tmp/packages DOTNET_NOLOGO=1
dotnet restore --force-evaluate --no-http-cache -p:RestoreLockedMode=false

# The SDK leaves out what it brings itself (the app host of its own architecture), so one machine never downloads the full list.
runtime=$(dotnet msbuild "$project" -getProperty:BundledNETCoreAppPackageVersion)
mapfile -t ids < <(sed -nE 's/.*<PackageDownloadPin Include="([^|"]+)\|.*/\1/p' "$targets")
((${#ids[@]})) || { echo "no packages listed in $targets" >&2; exit 1; }
{
  echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework>'
  echo '<DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences></PropertyGroup><ItemGroup>'
  printf "<PackageDownload Include=\"%s\" Version=\"[$runtime]\" />\n" "${ids[@]}"
  echo '</ItemGroup></Project>'
} > "$tmp/pins.csproj"
dotnet restore "$tmp/pins.csproj" --configfile nuget.config

# The hashes become the reference, so the packages must have a valid signature now.
find "$NUGET_PACKAGES" -name '*.nupkg' -print0 | xargs -0 dotnet nuget verify --all -v minimal > "$tmp/verify.log" ||
  { cat "$tmp/verify.log" >&2; echo "a package has no valid signature; hashes not written" >&2; exit 1; }

for id in "${ids[@]}"; do
  hash=$(sed -nE 's/.*"contentHash": *"([^"]+)".*/\1/p' "$NUGET_PACKAGES/${id,,}/$runtime/.nupkg.metadata")
  [[ -n $hash ]] || { echo "no hash for $id $runtime" >&2; exit 1; }
  echo "    <PackageDownloadPin Include=\"$id|$runtime|$hash\" />"
done > "$tmp/pins"
awk -v pins="$tmp/pins" '/<PackageDownloadPin /{ if (!done) while ((getline l < pins) > 0) print l; done = 1; next } { print }' "$targets" > "$tmp/targets"
cat "$tmp/targets" > "$targets"

# The build accepts the result. Fails if a new SDK downloads a package that is not in the list yet: add a line for it and run again.
dotnet restore --locked-mode
dotnet msbuild "$project" -t:CheckPackageDownloads
echo "lock files and hashes are written for SDK $pin, runtime $runtime"
