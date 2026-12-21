#!/usr/bin/env bash
# Builds P2PShare.app from the osx-arm64 publish of the window (packaging/publish.sh) and puts it
# in a disk image with a link to /Applications.
#
#   packaging/macos/build-dmg.sh <version> [publish-dir] [dist-dir]
#
# Runs on macOS only (codesign, hdiutil). The app is signed ad hoc, not with a Developer ID, and
# not notarized: Apple silicon only runs signed code, and an ad hoc signature is the most that can
# be done without an Apple developer account. Gatekeeper still asks the user to allow it.
set -euo pipefail

version=${1:?usage: build-dmg.sh <version> [publish-dir] [dist-dir]}
publish_root=${2:-artifacts/publish}
dist=${3:-artifacts/dist}

repo=$(cd "$(dirname "$0")/../.." && pwd)
cd "$repo"

src="$publish_root/osx-arm64/desktop"
if [ ! -x "$src/P2PShare.Desktop" ]; then
  echo "No osx-arm64 publish in $publish_root; run packaging/publish.sh osx-arm64 $version first." >&2
  exit 1
fi
numeric=${version%%-*}

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
app="$work/P2PShare.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp -R "$src/." "$app/Contents/MacOS/"
cp assets/p2pshare.icns "$app/Contents/Resources/P2PShare.icns"
cp LICENSE LICENSE-MIT LICENSE-APACHE LICENSE-BSD-3-Clause "$app/Contents/Resources/"
sed -e "s/@NUMERIC_VERSION@/$numeric/g" -e "s/@VERSION@/$version/g" packaging/macos/Info.plist > "$app/Contents/Info.plist"
plutil -lint "$app/Contents/Info.plist"

# Everything in Contents/MacOS counts as code to codesign, the .NET assemblies included, so each
# file is signed before the bundle is (the approach Avalonia documents for .app bundles). The main
# executable is left for last: signing it signs the bundle, which needs everything else signed.
# The old signature is removed first: some .NET runtime libraries carry one dated a few minutes off,
# and codesign refuses to replace it ("timestamps differ by 182 seconds", dotnet/dotnet#11831).
find "$app/Contents/MacOS" -type f ! -name P2PShare.Desktop -print0 | while IFS= read -r -d '' file; do
  codesign --remove-signature "$file" 2>/dev/null || true # most files have none
  codesign --force --sign - "$file"
done
codesign --force --sign - "$app"
codesign --verify --deep --verbose=2 "$app"

stage="$work/dmg"
mkdir "$stage"
cp -R "$app" "$stage/"
ln -s /Applications "$stage/Applications"
cp packaging/macos/READ-ME-FIRST.txt "$stage/"

mkdir -p "$dist"
dmg="$(cd "$dist" && pwd)/p2pshare-$version-osx-arm64.dmg"
rm -f "$dmg"
# hdiutil now and then fails with "Resource busy" on build machines; a retry gets past it.
for attempt in 1 2 3; do
  if hdiutil create -volname "P2PShare $version" -srcfolder "$stage" -fs HFS+ -format UDZO -ov "$dmg"; then break; fi
  if [ "$attempt" = 3 ]; then exit 1; fi
  sleep 10
done
echo "Built $dmg"
