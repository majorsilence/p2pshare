#!/usr/bin/env bash
# Builds the browser version of the window (P2PShare.Web) into a folder the service can serve: its
# "web" folder, next to the service, or --web-root.
#
#   packaging/build-web.sh [output-dir] [version]      (default artifacts/web)
#
# Needs the .NET 10 SDK with the wasm-tools workload (dotnet workload install wasm-tools) and
# python on the PATH, which that workload's compiler uses. The result is the same for every
# platform, so one build serves all the packages.
set -euo pipefail

repo=$(cd "$(dirname "$0")/.." && pwd)
out=${1:-"$repo/artifacts/web"}
version=${2:-}
mkdir -p "$out"
out=$(cd "$out" && pwd)
cd "$repo"

stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT

args=(src/P2PShare.Web/P2PShare.Web.csproj --configuration Release --nologo -p:WasmBuildNative=true --output "$stage")
if [ -n "$version" ]; then args+=(-p:Version="$version"); fi
dotnet publish "${args[@]}"

# Without the UI toolkit's native libraries linked in, the page loads and then shows nothing. The
# runtime alone is about 3 MB; with them it is over twice that.
native=$(find "$stage/wwwroot/_framework" -name 'dotnet.native*.wasm' | head -n 1)
if [ -z "$native" ] || [ "$(wc -c < "$native")" -lt 5000000 ]; then
  echo "The native libraries were not linked in. Is the wasm-tools workload installed?" >&2
  exit 1
fi

rm -rf "${out:?}"/*
cp -R "$stage/wwwroot/." "$out/"
# Source maps are for debugging the toolkit's own scripts.
find "$out" -name '*.map' -delete -o -name '*.map.br' -delete -o -name '*.map.gz' -delete

echo "Web interface built in $out"
