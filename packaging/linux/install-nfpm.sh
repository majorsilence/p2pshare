#!/usr/bin/env bash
# Installs a pinned nfpm (https://nfpm.goreleaser.com) into /usr/local/bin, after checking the
# download against the checksum the nfpm project published for it.
set -euo pipefail

version=2.49.0
case "$(uname -m)" in
  x86_64) asset=nfpm_${version}_Linux_x86_64.tar.gz
          sha256=2afaa5ffb5e3493402e31e7c67a5a1fb42133e3f66fc315ca0051934125561c7 ;;
  aarch64|arm64) asset=nfpm_${version}_Linux_arm64.tar.gz
          sha256=d4eee71839e92c68cbd3b101640bad32d2856fc551acae0635be9118e48c9d9c ;;
  *) echo "No pinned nfpm for $(uname -m)" >&2; exit 1 ;;
esac

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
curl -fsSL --retry 3 -o "$tmp/$asset" "https://github.com/goreleaser/nfpm/releases/download/v${version}/${asset}"
echo "$sha256  $tmp/$asset" | sha256sum -c -
tar -xzf "$tmp/$asset" -C "$tmp" nfpm
install -m 0755 "$tmp/nfpm" "${NFPM_INSTALL_DIR:-/usr/local/bin}/nfpm"
"${NFPM_INSTALL_DIR:-/usr/local/bin}/nfpm" --version | head -n 3
