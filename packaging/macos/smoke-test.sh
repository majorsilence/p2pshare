#!/usr/bin/env bash
# Checks the macOS disk image: the app inside is a valid (ad hoc) signed bundle that starts and
# keeps its window open, and the service from the same publish runs (and its launchd job file is
# valid). Offline: the window is pointed at a closed local port, and the service only prints its
# token.
#
#   packaging/macos/smoke-test.sh <dmg> <service publish dir> [screenshot.png]
set -euo pipefail
dmg=$1
service_dir=$2
screenshot=${3:-}

work=$(mktemp -d)
mount="$work/mnt"
mkdir "$mount"
hdiutil attach -nobrowse -readonly -mountpoint "$mount" "$dmg"
cp -R "$mount/P2PShare.app" "$work/"
test -L "$mount/Applications"
hdiutil detach "$mount"

app="$work/P2PShare.app"
codesign --verify --deep --verbose=2 "$app"
plutil -lint "$app/Contents/Info.plist"

P2PSHARE_HOME="$work/home" "$service_dir/P2PShare.Service" --print-token > /dev/null
test -s "$work/home/service-token"

# The launchd job files install-service.sh would write (for a login, and for a system service) are
# valid property lists. Loading one needs a real login session, so that is not tried here.
repo=$(cd "$(dirname "$0")/../.." && pwd)
"$repo/packaging/macos/install-service.sh" --print-plist > "$work/agent.plist"
plutil -lint "$work/agent.plist"
"$repo/packaging/macos/install-service.sh" --system --print-plist > "$work/daemon.plist"
plutil -lint "$work/daemon.plist"
grep -q '<key>UserName</key>' "$work/daemon.plist"
! grep -q '<key>UserName</key>' "$work/agent.plist"

"$app/Contents/MacOS/P2PShare.Desktop" --connect http://127.0.0.1:9 --token smoke-test-token-not-real > "$work/window.log" 2>&1 &
window=$!
sleep 20
if ! kill -0 "$window" 2>/dev/null; then
  echo "The window exited:" >&2
  cat "$work/window.log" >&2
  exit 1
fi
if [ -n "$screenshot" ]; then screencapture -x "$screenshot" || true; fi
kill "$window"
rm -rf "$work"
echo "macOS smoke test passed: $dmg"
