#!/usr/bin/env bash
# Fails if a binary needs a newer glibc than the README names. An update of the build image or the SDK could raise it unnoticed.
# Usage: glibc.sh BINARY     Needs readelf.
set -euo pipefail
[[ $# == 1 && -f $1 ]] || { echo "usage: glibc.sh BINARY" >&2; exit 2; }

documented=$(sed -nE 's/^\| C library \| glibc ([0-9]+\.[0-9]+) .*/\1/p' "$(dirname "$0")/../README.md")
[[ $documented =~ ^[0-9]+\.[0-9]+$ ]] || { echo "no glibc version found in the requirements of the README" >&2; exit 2; }
info=$(readelf -W --version-info "$1")
# A name without a number, such as GLIBC_ABI_DT_RELR, is a need that no version here can stand for.
odd=$(grep -oE 'Name: GLIBC_[A-Z][A-Z_]*' <<<"$info" | sort -u || true)
[[ -z $odd ]] || { echo "FAIL: $1 needs ${odd//Name: /}: find out which glibc has it" >&2; exit 1; }
needed=$(grep -oE 'GLIBC_[0-9.]+' <<<"$info" | sed 's/GLIBC_//' | sort -uV | tail -1 || true)
[[ -n $needed ]] || { echo "no glibc version found in $1" >&2; exit 2; }

if [[ $(printf '%s\n' "$needed" "$documented" | sort -V | tail -1) != "$documented" ]]; then
  echo "FAIL: $1 needs glibc $needed, the README says $documented" >&2
  exit 1
fi
echo "ok: $1 needs glibc $needed, the README says $documented"
