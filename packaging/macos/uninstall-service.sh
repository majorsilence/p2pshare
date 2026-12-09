#!/usr/bin/env bash
# Stops the P2PShare engine's launchd job and removes it, with the copy of the service that
# install-service.sh made. The undo of install-service.sh. The data folder (the search index,
# settings, token, web logins), the log and anything downloaded stay where they are.
#
#   ./uninstall-service.sh              remove the LaunchAgent (as yourself)
#   sudo ./uninstall-service.sh --system   remove the LaunchDaemon
#
# Doing nothing is success when no job is installed.
set -euo pipefail

label=io.github.majorsilence.p2pshare.service

die() { echo "uninstall-service.sh: $*" >&2; exit 1; }

system=0
for arg in "$@"; do
  case "$arg" in
    --system) system=1 ;;
    -h|--help) echo "Usage: uninstall-service.sh [--system]   (--system: the LaunchDaemon; run with sudo)"; exit 0 ;;
    *) die "Unknown option: $arg" ;;
  esac
done

if [ "$system" = 1 ]; then
  [ "$(id -u)" = 0 ] || die "--system needs root: sudo $0 --system"
  support="/Library/Application Support/P2PShare"
  plist="/Library/LaunchDaemons/$label.plist"
  domain=system
else
  [ "$(id -u)" != 0 ] || die "Run this as yourself, without sudo (a system service is --system)."
  support="$HOME/Library/Application Support/P2PShare"
  plist="$HOME/Library/LaunchAgents/$label.plist"
  domain="gui/$(id -u)"
fi
install_dir="$support/service"

[ "$(uname -s)" = Darwin ] || die "This is for macOS (launchd)."

if [ ! -e "$plist" ] && [ ! -d "$install_dir" ]; then
  echo "No P2PShare $([ "$system" = 1 ] && echo daemon || echo agent) is installed."
  exit 0
fi

launchctl bootout "$domain/$label" >/dev/null 2>&1 || true
rm -f "$plist"
case "$install_dir" in
  */P2PShare/service) rm -rf "$install_dir" ;;
  *) die "Refusing to remove $install_dir." ;;
esac
rmdir "$support" 2>/dev/null || true

echo "The P2PShare engine is stopped and removed."
echo "Its data (default ~/.p2pshare), its log and your downloads are still there; delete them to remove them."
