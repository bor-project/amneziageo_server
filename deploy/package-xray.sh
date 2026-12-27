#!/usr/bin/env bash
# Installs the pinned Xray executable and its license.
set -euo pipefail

runtime=${1:?runtime required}
out=${2:?output directory required}
version=26.12.22
case "$runtime" in
  linux-x64|amd64)
    name=Xray-linux-64.zip
    digest=70d9c5eaee8950b117c1a00ee118ae1e65d3bfd4217c7447a4b37b0cb9d7d34e
    ;;
  linux-arm64|arm64)
    name=Xray-linux-arm64-v8a.zip
    digest=8285bb6947cd549abdee391ec022860bdf1230a410b4fc57bd2ecbedbe9c4bd6
    ;;
  *)
    echo "Unsupported Xray architecture $runtime" >&2
    exit 1
    ;;
esac

stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
url="https://github.com/XTLS/Xray-core/releases/download/v$version/$name"
curl --proto '=https' --location --fail --silent --show-error --retry 3 --connect-timeout 15 --max-time 900 \
  --output "$stage/$name" "$url"
printf '%s  %s\n' "$digest" "$stage/$name" | sha256sum --check
unzip -q "$stage/$name" xray LICENSE -d "$stage"
install -Dm755 "$stage/xray" "$out/xray"
install -Dm644 "$stage/LICENSE" "$out/licenses/Xray-core.txt"
