#!/usr/bin/env bash
# Publishes the window (P2PShare.Desktop) and the headless service (P2PShare.Service) for one
# runtime, self-contained, and zips them.
#
#   packaging/publish.sh <rid> <version> [publish-dir] [dist-dir]
#
#   <rid>      osx-arm64, win-x64, win-arm64, linux-x64 or linux-arm64
#   <version>  1.2.3 or 1.2.3-beta.1 (no leading "v")
#
# Leaves <publish-dir>/<rid>/desktop and <publish-dir>/<rid>/service (default: artifacts/publish)
# and <dist-dir>/p2pshare-<version>-<rid>.zip (default: artifacts/dist). The two apps get separate
# folders because they don't share one set of framework files: the service is built against newer
# Microsoft.Extensions / System.Text.Json packages than the window.
#
# Runs on Linux, macOS and Windows (Git Bash). Build Linux and macOS zips on Linux or macOS, so the
# executables keep their exec bit.
set -euo pipefail

rid=${1:?usage: publish.sh <rid> <version> [publish-dir] [dist-dir]}
version=${2:?usage: publish.sh <rid> <version> [publish-dir] [dist-dir]}
publish_root=${3:-artifacts/publish}
dist=${4:-artifacts/dist}

case "$rid" in
  osx-arm64|win-x64|win-arm64|linux-x64|linux-arm64) ;;
  *) echo "Unsupported runtime: $rid" >&2; exit 2 ;;
esac
if ! [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
  echo "Version must look like 1.2.3 or 1.2.3-beta.1, got: $version" >&2
  exit 2
fi

repo=$(cd "$(dirname "$0")/.." && pwd)
cd "$repo"

out="$publish_root/$rid"
rm -rf "$out"
mkdir -p "$out" "$dist"

publish() {
  local project=$1 dest=$2
  # DebugType=embedded keeps line numbers in our own stack traces without separate .pdb files.
  dotnet publish "$project" \
    --configuration Release \
    --runtime "$rid" \
    --self-contained true \
    --nologo \
    -p:Version="$version" \
    -p:DebugType=embedded \
    -p:PublishSingleFile=false \
    --output "$dest"
  # What .pdb files are left come from NuGet packages (SkiaSharp and HarfBuzz ship ~100 MB of
  # native symbols); nobody installing the app needs them.
  find "$dest" -name '*.pdb' -type f -delete
}

publish src/P2PShare.Desktop/P2PShare.Desktop.csproj "$out/desktop"
publish src/P2PShare.Service/P2PShare.Service.csproj "$out/service"

if [[ "$rid" != win-* ]]; then
  chmod 0755 "$out/desktop/P2PShare.Desktop" "$out/service/P2PShare.Service"
fi

# The zip holds one top-level folder, so unpacking it never spills files into the current folder.
# The publish folders stay exactly what dotnet wrote; the installers add their own extras.
name="p2pshare-$version-$rid"
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
mkdir "$stage/$name"
cp -R "$out/desktop" "$out/service" "$stage/$name/"
extras=(packaging/README.txt)
# What each platform needs to run the service by hand from the zip.
case "$rid" in
  win-*) extras+=(packaging/windows/install-service.ps1 packaging/windows/uninstall-service.ps1) ;;
  linux-*) extras+=(deploy/p2pshare.service) ;;
esac
for extra in "${extras[@]}"; do
  dest="$stage/$name/service"
  [ "$extra" = packaging/README.txt ] && dest="$stage/$name"
  cp "$extra" "$dest/"
  chmod 0644 "$dest/$(basename "$extra")"
done

zip_path="$(cd "$dist" && pwd)/$name.zip"
rm -f "$zip_path"
if command -v zip >/dev/null 2>&1; then
  (cd "$stage" && zip -q -r -X "$zip_path" "$name")
elif command -v 7z >/dev/null 2>&1; then
  (cd "$stage" && 7z a -tzip -bd -bso0 "$zip_path" "$name")
else
  echo "Neither zip nor 7z is installed." >&2
  exit 1
fi

echo "Published $rid $version:"
echo "  $out/desktop"
echo "  $out/service"
echo "  $zip_path"
