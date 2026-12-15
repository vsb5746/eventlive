#!/usr/bin/env bash
# Linux FFmpeg for development and CI tests: the same pinned build line as the Windows one (SOURCE.txt, D-106), so
# tests check the flags against the FFmpeg that ships. Usage: tools/ffmpeg/get-ffmpeg.sh [target dir, default /tmp/ff]
set -euo pipefail
url="https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-11-30-12-45/ffmpeg-n9.1-7-gb19b76de55-linux64-gpl-9.1.tar.xz"
sha256="1baa4ab43583a6c9882e7c7e61ed3bf16f8f09254c9a4265d616c30fe1fdf173"
target="${1:-/tmp/ff}"
tmp="$(mktemp -d)"
curl -sSL -o "$tmp/ff.tar.xz" "$url"
echo "$sha256  $tmp/ff.tar.xz" | sha256sum -c -
mkdir -p "$target"
tar -xf "$tmp/ff.tar.xz" -C "$target" --strip-components=1
rm -rf "$tmp"
"$target/bin/ffmpeg" -hide_banner -version | head -1
