#!/bin/sh
# Downloads the pinned OpenVINO wheel (pins.env), checks its SHA-256 and keeps only the libraries
# the server upscaler loads, plus their licences.
#
# Usage: distribution/openvino/fetch.sh [rid] [destination]
#   rid          linux-x64 (default) or win-x64
#   destination  default .artifacts/openvino/<rid>, which the Maki.Api build copies to openvino/
#
# Needs curl or wget, sha256sum and unzip. POSIX sh, so it runs in the Alpine stage of the Dockerfile.
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
rid="${1:-linux-x64}"
default_dest="$here/../../.artifacts/openvino/$rid"
dest="${2:-$default_dest}"
. "$here/pins.env"

case "$rid" in
  linux-x64) url="$OPENVINO_LINUX_X64_URL"; sha="$OPENVINO_LINUX_X64_SHA256"; files="$OPENVINO_LINUX_X64_FILES" ;;
  win-x64) url="$OPENVINO_WIN_X64_URL"; sha="$OPENVINO_WIN_X64_SHA256"; files="$OPENVINO_WIN_X64_FILES" ;;
  *) echo "OpenVINO is not shipped for $rid" >&2; exit 1 ;;
esac

# Every library and the licence must be in a folder for it to count as fetched.
complete() {
  [ -f "$1/licenses/LICENSE" ] || return 1
  for f in $files; do [ -f "$1/$f" ] || return 1; done
}

# Only the default folder keeps a stamp, so a Docker stage copies nothing but the libraries.
stamp=""
if [ "$dest" = "$default_dest" ]; then
  stamp="$dest.stamp"
  if [ -f "$stamp" ] && [ "$(cat "$stamp")" = "$sha $files" ] && complete "$dest"; then
    echo "OpenVINO $OPENVINO_VERSION for $rid is already in $dest"
    exit 0
  fi
fi

work="$(mktemp -d)"
stage=""
trap 'rm -rf "$work" ${stage:+"$stage"}' EXIT
wheel="$work/openvino.whl"
echo "Downloading OpenVINO $OPENVINO_VERSION for $rid"
if command -v curl > /dev/null 2>&1; then
  curl -fsSL --retry 3 -o "$wheel" "$url"
else
  wget -q -O "$wheel" "$url"
fi
if ! echo "$sha  $wheel" | sha256sum -c - > /dev/null 2>&1; then
  echo "SHA-256 mismatch for $url (expected $sha)" >&2
  exit 1
fi

info="openvino-$OPENVINO_VERSION.dist-info/licenses"
members=""
for f in $files; do members="$members openvino/libs/$f"; done
# shellcheck disable=SC2086
unzip -q "$wheel" $members "$info/LICENSE" "$info/licensing/*" -d "$work/x"

# Staged beside the destination, checked, then swapped in, so a failed fetch never leaves a partial folder.
mkdir -p "$(dirname "$dest")"
stage="$(mktemp -d "$(dirname "$dest")/.openvino-stage.XXXXXX")"
mkdir -p "$stage/licenses"
for f in $files; do cp "$work/x/openvino/libs/$f" "$stage/"; done
cp "$work/x/$info/LICENSE" "$work/x/$info/licensing/"*.txt "$stage/licenses/"
if ! complete "$stage"; then
  echo "The wheel did not give every file in $files" >&2
  exit 1
fi
chmod -R a+rX "$stage"

[ -n "$stamp" ] && rm -f "$stamp"
rm -rf "$dest"
mv "$stage" "$dest"
stage=""
[ -n "$stamp" ] && echo "$sha $files" > "$stamp"
echo "OpenVINO $OPENVINO_VERSION for $rid is in $dest ($(du -sh "$dest" | cut -f1))"
