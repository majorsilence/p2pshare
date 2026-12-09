#!/usr/bin/env bash
# Installs the headless P2PShare engine as a launchd job on macOS and starts it: the counterpart of
# the p2pshare-service package (systemd) and packaging/windows/install-service.ps1. See DEPLOYING.md.
#
# Run it from the service folder of the unpacked release zip (the one with P2PShare.Service in it),
# as yourself:
#
#   ./install-service.sh              a LaunchAgent: starts when you log in
#   sudo ./install-service.sh --system   a LaunchDaemon: starts at boot, before anyone logs in
#
# Either way the engine runs as you (not a service account), so it keeps its data in your
# ~/.p2pshare, and a window you start finds it by itself. It copies the service to a stable folder
# first, because a service run from ~/Downloads is a moved-or-deleted folder away from stopping.
# Running it again upgrades: it stops the job, replaces the copy, and loads the job again.
#
# Not run on a real Mac yet: README "Known limitations".
set -euo pipefail

label=io.github.majorsilence.p2pshare.service
here=$(cd "$(dirname "$0")" && pwd)

usage() {
  cat <<'EOF'
Usage: install-service.sh [--system] [--user NAME] [--service-dir DIR] [--data-dir DIR]
                          [--no-start] [--print-plist]

  --system          install a LaunchDaemon in /Library/LaunchDaemons (starts at boot; run with sudo)
                    instead of a LaunchAgent in ~/Library/LaunchAgents (starts when you log in)
  --user NAME       with --system: the account to run as (default: the user who ran sudo)
  --service-dir DIR the folder holding P2PShare.Service (default: the folder this script is in)
  --data-dir DIR    settings, the search index, the token (default: ~/.p2pshare of that account)
  --no-start        write the job and leave it unloaded
  --print-plist     print the job file this would install and change nothing (works anywhere)
EOF
}

die() { echo "install-service.sh: $*" >&2; exit 1; }

system=0 no_start=0 print_plist=0 service_dir="" data_dir="" run_user=""
while [ $# -gt 0 ]; do
  case "$1" in
    --system) system=1 ;;
    --no-start) no_start=1 ;;
    --print-plist) print_plist=1 ;;
    --service-dir) service_dir=${2:?--service-dir needs a folder}; shift ;;
    --data-dir) data_dir=${2:?--data-dir needs a folder}; shift ;;
    --user) run_user=${2:?--user needs an account name}; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
  shift
done
if [ -n "$run_user" ] && [ "$system" = 0 ]; then die "--user goes with --system."; fi

# The home folder of an account, as the directory service says (what ~name expands to).
home_of() {
  local name=$1 home
  [[ "$name" =~ ^[A-Za-z0-9._-]+$ ]] || die "'$name' is not a plain account name."
  home=$(eval "printf '%s' ~$name")
  case "$home" in
    /*) printf '%s' "$home" ;;
    *) die "Can't find the home folder of the account '$name'." ;;
  esac
}

if [ "$system" = 1 ]; then
  run_as=${run_user:-${SUDO_USER:-}}
  if [ -z "$run_as" ] || [ "$run_as" = root ]; then
    [ "$print_plist" = 1 ] || die "The engine runs as your account, not root: run 'sudo $0 --system' from your own account, or name one with --user."
    run_as=$(id -un)
  fi
  [ "$print_plist" = 1 ] || [ "$(id -u)" = 0 ] || die "--system needs root: sudo $0 --system"
  home=$(home_of "$run_as")
  support="/Library/Application Support/P2PShare"
  log_dir=/Library/Logs/P2PShare
  plist_dir=/Library/LaunchDaemons
  domain=system
else
  [ "$print_plist" = 1 ] || [ "$(id -u)" != 0 ] || die "Run this as yourself, without sudo (a system service is --system)."
  run_as=$(id -un)
  home=$HOME
  support="$home/Library/Application Support/P2PShare"
  log_dir="$home/Library/Logs/P2PShare"
  plist_dir="$home/Library/LaunchAgents"
  domain="gui/$(id -u)"
fi
install_dir="$support/service"
data_dir=${data_dir:-$home/.p2pshare}
plist="$plist_dir/$label.plist"

template=""
for candidate in "$here/$label.plist" "$here/../../deploy/$label.plist"; do
  if [ -f "$candidate" ]; then template=$candidate; break; fi
done
[ -n "$template" ] || die "Can't find $label.plist next to this script."

# Fills in the template. Values are escaped for XML, then for sed's replacement side.
esc() { printf '%s' "$1" | sed -e 's/&/\&amp;/g' -e 's/</\&lt;/g' -e 's/>/\&gt;/g' | sed -e 's/[\\&|]/\\&/g'; }
render_plist() {
  local run_as_line=""
  if [ "$system" = 1 ]; then run_as_line="<key>UserName</key><string>$(esc "$run_as")</string>"; fi
  sed -e "s|@SERVICE_DIR@|$(esc "$install_dir")|g" \
      -e "s|@DATA_DIR@|$(esc "$data_dir")|g" \
      -e "s|@HOME@|$(esc "$home")|g" \
      -e "s|@LOG_DIR@|$(esc "$log_dir")|g" \
      "$template" |
    if [ "$system" = 1 ]; then sed -e "s|<!--RUN_AS-->|$run_as_line|"; else sed -e '/<!--RUN_AS-->/d'; fi
}

if [ "$print_plist" = 1 ]; then
  render_plist
  exit 0
fi

[ "$(uname -s)" = Darwin ] || die "This is for macOS (launchd). On Linux use the p2pshare-service package, on Windows install-service.ps1."
[ -n "$service_dir" ] || service_dir=$here
service_dir=$(cd "$service_dir" && pwd) || die "Can't open the service folder $service_dir."
[ -x "$service_dir/P2PShare.Service" ] || die "$service_dir has no P2PShare.Service. Run this from the service folder of the unpacked zip, or pass --service-dir."

echo "Installing the P2PShare engine as a launchd $([ "$system" = 1 ] && echo daemon || echo agent), running as $run_as."

# An installed copy holds its files open; stop the job before they are replaced.
launchctl bootout "$domain/$label" >/dev/null 2>&1 || true

if [ "$service_dir" != "$install_dir" ]; then
  case "$install_dir" in
    */P2PShare/service) ;;
    *) die "Refusing to replace $install_dir." ;;
  esac
  rm -rf "$install_dir"
  mkdir -p "$install_dir"
  cp -R "$service_dir/." "$install_dir/"
fi

mkdir -p "$log_dir"
if [ "$system" = 1 ]; then chown "$run_as" "$log_dir"; fi

mkdir -p "$plist_dir"
render_plist > "$plist"
chmod 644 "$plist"
if [ "$system" = 1 ]; then chown root:wheel "$plist"; fi
plutil -lint "$plist" >/dev/null || die "The job file written to $plist is not a valid property list."

echo "  service:  $install_dir"
echo "  job file: $plist"
echo "  data:     $data_dir"
echo "  log:      $log_dir/service.log"

if xattr -p com.apple.quarantine "$install_dir/P2PShare.Service" >/dev/null 2>&1; then
  echo
  echo "These files still carry the download quarantine flag, and macOS may refuse to run the service."
  echo "If it doesn't start, remove the flag from the unpacked zip and install again:"
  echo "  xattr -dr com.apple.quarantine <the unpacked folder>"
fi

if [ "$no_start" = 1 ]; then
  echo
  echo "Not loaded. To start it: launchctl bootstrap $domain '$plist'"
  exit 0
fi

loaded=0
for attempt in 1 2 3; do
  if launchctl bootstrap "$domain" "$plist"; then loaded=1; break; fi
  sleep 3
done
if [ "$loaded" = 0 ]; then
  echo >&2
  echo "launchctl could not load the job. It is installed and will load at $([ "$system" = 1 ] && echo boot || echo "your next login")." >&2
  [ "$system" = 1 ] || echo "(An agent needs you to be logged in at the Mac itself; over ssh, use --system.)" >&2
  exit 1
fi

# Any answer, even "401 no token", means it is listening.
up=0
for _ in $(seq 1 20); do
  if curl -s -o /dev/null --max-time 2 http://127.0.0.1:6980/; then up=1; break; fi
  sleep 2
done
echo
if [ "$up" = 1 ]; then
  echo "The P2PShare engine is running and listening on http://127.0.0.1:6980."
else
  echo "Loaded, but nothing answered on http://127.0.0.1:6980 within 40 seconds. Look at $log_dir/service.log"
fi
echo "Its token, for a window on another machine or a script:  cat '$data_dir/service-token'"
echo "A login for the web interface:  P2PSHARE_HOME='$data_dir' '$install_dir/P2PShare.Service' --add-user NAME"
echo "A window started as $run_as finds the engine by itself."
echo "To remove it: '$install_dir/uninstall-service.sh'$([ "$system" = 1 ] && echo ' --system' || true)"
