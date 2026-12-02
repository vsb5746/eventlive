#!/usr/bin/env bash
# Linux MediaMTX for development and CI tests (the app ships the Windows build, see get-mediamtx.ps1; D-050).
set -euo pipefail
version="v1.21.4"
sha256="be0c05d9c8af8338116977e7f1c3fcb409fbf882075e5ab075cf8baad76a59d2"
here="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"
curl -sSL -o "$tmp/m.tar.gz" "https://github.com/bluenviron/mediamtx/releases/download/$version/mediamtx_${version}_linux_amd64.tar.gz"
echo "$sha256  $tmp/m.tar.gz" | sha256sum -c -
tar -xzf "$tmp/m.tar.gz" -C "$tmp" mediamtx LICENSE
mv "$tmp/mediamtx" "$here/mediamtx"
mv "$tmp/LICENSE" "$here/LICENSE.txt"
rm -rf "$tmp"
"$here/mediamtx" --version
