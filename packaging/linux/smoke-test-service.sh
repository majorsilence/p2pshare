#!/usr/bin/env bash
# Installs the p2pshare-service package on a machine running systemd and checks that the service is
# enabled, running as its own user and answering its API; that the web interface needs a login and
# serves its files once there is one; that an upgrade restarts it; and that removing the package
# stops and disables it but keeps its data. Run as root:
#
#   packaging/linux/smoke-test-service.sh <p2pshare-service .deb or .rpm>
#
# The service is kept off the network (PrivateNetwork=yes in a drop-in), so this never touches the
# public DHT; the API is reached from inside the service's own network namespace.
set -euo pipefail
# apt takes a local file only as an absolute (or ./) path.
pkg=$(readlink -f "$1")
[ -d /run/systemd/system ] || { echo "systemd is not running here" >&2; exit 1; }

dropin=/etc/systemd/system/p2pshare.service.d
mkdir -p "$dropin"
printf '[Service]\nPrivateNetwork=yes\n' > "$dropin/offline.conf"
trap 'rm -rf "$dropin"; systemctl daemon-reload || true' EXIT

install_pkg() {
  case "$pkg" in
    *.deb) DEBIAN_FRONTEND=noninteractive apt-get install -y "$@" "$pkg" ;;
    *.rpm) if [ "${1:-}" = --reinstall ]; then dnf reinstall -y "$pkg"; else dnf install -y "$pkg"; fi ;;
  esac
}

echo "== install"
install_pkg
systemctl is-enabled p2pshare.service
systemctl is-active p2pshare.service
getent passwd p2pshare
test "$(stat -c '%U %a' /var/lib/p2pshare)" = "p2pshare 750"

pid=$(systemctl show -p MainPID --value p2pshare.service)
test "$(stat -c %U "/proc/$pid")" = p2pshare
token_file=/var/lib/p2pshare/.p2pshare/service-token
test "$(stat -c '%U %a' "$token_file")" = "p2pshare 600"
token=$(cat "$token_file")

echo "== API"
answered=
for _ in $(seq 1 30); do
  if nsenter -t "$pid" -n curl -fsS -H "Authorization: Bearer $token" http://127.0.0.1:6980/api/overview; then
    answered=1
    break
  fi
  sleep 1
done
echo
[ -n "$answered" ] || { journalctl -u p2pshare --no-pager | tail -50; exit 1; }
code=$(nsenter -t "$pid" -n curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:6980/api/overview)
[ "$code" = 401 ] || { echo "expected 401 without the token, got $code" >&2; exit 1; }

echo "== web interface"
web() { nsenter -t "$pid" -n curl -s "$@"; }
base=http://127.0.0.1:6980
test -f /opt/p2pshare/service/web/index.html
[ "$(web -o /dev/null -w '%{http_code}' "$base/login")" = 200 ]
# Before logging in, the interface isn't there.
[ "$(web -o /dev/null -w '%{http_code}' "$base/main.js")" = 404 ]
[ "$(web -o /dev/null -w '%{http_code}' -H 'Accept: text/html' "$base/")" = 302 ]
# A login made through the installed command belongs to the service's user.
password="smoke-$(date +%s)-$RANDOM$RANDOM"
printf '%s
' "$password" | p2pshare-service --add-user smoke
test "$(stat -c '%U %a' /var/lib/p2pshare/.p2pshare/users.json)" = "p2pshare 600"
cookies=$(mktemp)
code=$(web -o /dev/null -w '%{http_code}' -c "$cookies" -H 'Content-Type: application/json'   --data-binary "{\"username\":\"smoke\",\"password\":\"$password\"}" "$base/auth/login")
[ "$code" = 200 ] || { echo "expected to sign in, got $code" >&2; exit 1; }
web -b "$cookies" "$base/" | grep -q 'main.js'
[ "$(web -o /dev/null -w '%{http_code}' -b "$cookies" "$base/_framework/dotnet.js")" = 200 ]
[ "$(web -o /dev/null -w '%{http_code}' -b "$cookies" "$base/api/overview")" = 200 ]
rm -f "$cookies"
p2pshare-service --remove-user smoke

echo "== upgrade (reinstalling the same package)"
install_pkg --reinstall
systemctl is-active p2pshare.service
[ "$(systemctl show -p MainPID --value p2pshare.service)" != "$pid" ] || { echo "the service was not restarted" >&2; exit 1; }

echo "== remove"
case "$pkg" in
  *.deb) DEBIAN_FRONTEND=noninteractive apt-get remove -y p2pshare-service ;;
  *.rpm) dnf remove -y p2pshare-service ;;
esac
if systemctl is-active --quiet p2pshare.service; then echo "still running after removal" >&2; exit 1; fi
if [ -e /usr/lib/systemd/system/p2pshare.service ] || [ -e /opt/p2pshare/service ]; then echo "files left behind" >&2; exit 1; fi
if compgen -G '/etc/systemd/system/*.wants/p2pshare.service' >/dev/null; then echo "still enabled after removal" >&2; exit 1; fi
test -f "$token_file"
echo "p2pshare-service smoke test passed: $pkg"
