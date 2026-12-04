#!/bin/sh
# Downloads the pinned 7-Zip release tarball (pins.env), checks its SHA-256 and extracts the
# standalone static binary (7zzs) plus License.txt.
#
# Usage: distribution/7zip/fetch.sh [rid] [destination]
#   rid          linux-x64 (default) or linux-arm64
#   destination  default .artifacts/7zip/<rid>, which the Maki.Api build copies to 7zip/
#
# Needs curl or wget, sha256sum, xz and tar. POSIX sh, so it runs in the Alpine stage of the Dockerfile.
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
rid="${1:-linux-x64}"
default_dest="$here/../../.artifacts/7zip/$rid"
dest="${2:-$default_dest}"
. "$here/pins.env"

case "$rid" in
  linux-x64) url="$SEVENZIP_LINUX_X64_URL"; sha="$SEVENZIP_LINUX_X64_SHA256"; files="$SEVENZIP_LINUX_X64_FILES" ;;
  linux-arm64) url="$SEVENZIP_LINUX_ARM64_URL"; sha="$SEVENZIP_LINUX_ARM64_SHA256"; files="$SEVENZIP_LINUX_ARM64_FILES" ;;
  *) echo "7-Zip fetch.sh supports linux-x64 and linux-arm64, not $rid" >&2; exit 1 ;;
esac

complete() {
  for f in $files; do [ -f "$1/$f" ] || return 1; done
  [ -f "$1/LGPL-2.1.txt" ] || return 1
  [ -x "$1/7zzs" ] || return 1
}

stamp=""
if [ "$dest" = "$default_dest" ]; then
  stamp="$dest.stamp"
  if [ -f "$stamp" ] && [ "$(cat "$stamp")" = "$sha $files" ] && complete "$dest"; then
    echo "7-Zip $SEVENZIP_VERSION for $rid is already in $dest"
    exit 0
  fi
fi

work="$(mktemp -d)"
stage=""
trap 'rm -rf "$work" ${stage:+"$stage"}' EXIT
archive="$work/7z.tar.xz"
echo "Downloading 7-Zip $SEVENZIP_VERSION for $rid"
if command -v curl > /dev/null 2>&1; then
  curl -fsSL --retry 3 -o "$archive" "$url"
else
  wget -q -O "$archive" "$url"
fi
if ! echo "$sha  $archive" | sha256sum -c - > /dev/null 2>&1; then
  echo "SHA-256 mismatch for $url (expected $sha)" >&2
  exit 1
fi

mkdir -p "$(dirname "$dest")"
stage="$(mktemp -d "$(dirname "$dest")/.7zip-stage.XXXXXX")"
# shellcheck disable=SC2086
xz -dc "$archive" | tar -xf - -C "$stage" $files
cp "$here/LGPL-2.1.txt" "$stage/LGPL-2.1.txt"
chmod 755 "$stage" "$stage/7zzs"
chmod 644 "$stage/License.txt" "$stage/LGPL-2.1.txt"
if ! complete "$stage"; then
  echo "The archive did not give every file in $files" >&2
  exit 1
fi

[ -n "$stamp" ] && rm -f "$stamp"
rm -rf "$dest"
mv "$stage" "$dest"
stage=""
[ -n "$stamp" ] && echo "$sha $files" > "$stamp"
echo "7-Zip $SEVENZIP_VERSION for $rid is in $dest ($(du -sh "$dest" | cut -f1))"
