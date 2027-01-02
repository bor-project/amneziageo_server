#!/usr/bin/env bash
# Installs the pinned Xray executable and its license.
set -euo pipefail

runtime=${1:?runtime required}
out=${2:?output directory required}
version=26.12.31
case "$runtime" in
  linux-x64|amd64)
    name=Xray-linux-64.zip
    digest=0bbcb82064445b3bac014f36769a5edb0450572648663980b37348c4ecd2b6dd
    ;;
  linux-arm64|arm64)
    name=Xray-linux-arm64-v8a.zip
    digest=4ec39fc76592cc756f213157852600e2b973721367f84cae63015ddffa8b3b03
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
