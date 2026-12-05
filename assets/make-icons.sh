#!/usr/bin/env bash
# Regenerates the icons in assets/ from p2pshare.svg. Needs rsvg-convert (librsvg2-bin), icotool
# (icoutils) and png2icns (icnsutils); on Debian or Ubuntu, or in a container:
#
#   docker run --rm -v "$PWD:/repo" -w /repo debian:13 bash -c \
#     'apt-get update -qq && apt-get install -y -qq librsvg2-bin icoutils icnsutils >/dev/null && assets/make-icons.sh'
#
#   png/p2pshare-<n>.png  for the Linux icon theme (hicolor) and anything else that wants a PNG
#   p2pshare.ico          Windows: the .exe, the window and the installer
#   p2pshare.icns         macOS: P2PShare.app
set -euo pipefail
cd "$(dirname "$0")"

mkdir -p png
for size in 16 24 32 48 64 128 256 512 1024; do
  rsvg-convert -w "$size" -h "$size" p2pshare.svg -o "png/p2pshare-$size.png"
done
# The 256 px image is stored as PNG inside the .ico (Windows Vista and later read that), so the
# file stays small.
icotool -c -o p2pshare.ico png/p2pshare-{16,24,32,48,64,128}.png --raw=png/p2pshare-256.png
png2icns p2pshare.icns png/p2pshare-{16,32,128,256,512,1024}.png > /dev/null
# The 1024 px image only feeds the .icns.
rm png/p2pshare-1024.png
ls -l p2pshare.ico p2pshare.icns png
