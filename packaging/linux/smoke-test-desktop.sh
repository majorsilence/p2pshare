#!/usr/bin/env bash
# Installs the p2pshare (window) .deb and checks the window starts and stays up under a virtual X
# server. It is pointed at a closed local port, so it shows its "can't reach the service" window
# and never starts an engine or touches the network. Run as root, with xvfb installed:
#
#   packaging/linux/smoke-test-desktop.sh <p2pshare .deb> [screenshot.png]
set -euo pipefail
# apt takes a local file only as an absolute (or ./) path.
pkg=$(readlink -f "$1")
screenshot=${2:-}

DEBIAN_FRONTEND=noninteractive apt-get install -y "$pkg"
test -x /opt/p2pshare/desktop/P2PShare.Desktop
test -f /usr/share/applications/p2pshare.desktop
if command -v desktop-file-validate >/dev/null; then desktop-file-validate /usr/share/applications/p2pshare.desktop; fi

Xvfb :99 -screen 0 1280x800x24 -nolisten tcp &
xvfb=$!
trap 'kill "$xvfb" 2>/dev/null || true' EXIT
sleep 2
DISPLAY=:99 p2pshare --connect http://127.0.0.1:9 --token smoke-test-token-not-real > /tmp/p2pshare-window.log 2>&1 &
sleep 20

window=
for proc in /proc/[0-9]*; do
  if [ "$(readlink "$proc/exe" 2>/dev/null)" = /opt/p2pshare/desktop/P2PShare.Desktop ]; then window=${proc#/proc/}; fi
done
if [ -z "$window" ]; then
  echo "The window exited:" >&2
  cat /tmp/p2pshare-window.log >&2
  exit 1
fi
if [ -n "$screenshot" ] && command -v import >/dev/null; then
  DISPLAY=:99 import -window root "$screenshot" || true
fi
kill "$window"
DEBIAN_FRONTEND=noninteractive apt-get remove -y p2pshare
[ ! -e /opt/p2pshare/desktop ] || { echo "files left behind" >&2; exit 1; }
echo "p2pshare window smoke test passed: $pkg"
