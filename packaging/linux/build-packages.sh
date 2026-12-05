#!/usr/bin/env bash
# Builds the Linux .deb and .rpm packages from a publish made by packaging/publish.sh:
#   p2pshare          the window   (/opt/p2pshare/desktop, /usr/bin/p2pshare, a .desktop entry)
#   p2pshare-service  the service  (/opt/p2pshare/service, the systemd unit, the p2pshare user)
#
#   packaging/linux/build-packages.sh <rid> <version> [publish-dir] [dist-dir]
#
# Needs nfpm on the PATH (packaging/linux/install-nfpm.sh fetches the pinned version).
set -euo pipefail

rid=${1:?usage: build-packages.sh <linux-x64|linux-arm64> <version> [publish-dir] [dist-dir]}
version=${2:?usage: build-packages.sh <linux-x64|linux-arm64> <version> [publish-dir] [dist-dir]}
publish_root=${3:-artifacts/publish}
dist=${4:-artifacts/dist}

case "$rid" in
  linux-x64) arch=amd64 ;;
  linux-arm64) arch=arm64 ;;
  *) echo "Not a Linux runtime: $rid" >&2; exit 2 ;;
esac

repo=$(cd "$(dirname "$0")/../.." && pwd)
cd "$repo"

if [ ! -x "$publish_root/$rid/desktop/P2PShare.Desktop" ] || [ ! -x "$publish_root/$rid/service/P2PShare.Service" ]; then
  echo "No publish for $rid in $publish_root; run packaging/publish.sh $rid $version first." >&2
  exit 1
fi

# nfpm expands ${VERSION}, ${ARCH} and ${MAINTAINER} itself, but not paths in `contents`, so
# ${PUBLISH_DIR} is filled in here.
export VERSION="$version" ARCH="$arch"
export MAINTAINER="${MAINTAINER:-P2PShare <https://github.com/majorsilence/p2pshare>}"
publish_dir="$publish_root/$rid"
mkdir -p "$dist"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

for pkg in desktop service; do
  sed "s|\${PUBLISH_DIR}|$publish_dir|g" "packaging/linux/nfpm-$pkg.yaml" > "$tmp/nfpm-$pkg.yaml"
  for format in deb rpm; do
    nfpm package --config "$tmp/nfpm-$pkg.yaml" --packager "$format" --target "$dist/"
  done
done
