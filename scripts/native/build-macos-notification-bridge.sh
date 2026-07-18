#!/usr/bin/env bash
set -euo pipefail

rid="${1:-osx-arm64}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source_file="$root/src/Tapal.Platform/Native/macOS/TapalNotifications.m"
output_dir="$root/artifacts/native/notifications/$rid"
output_file="$output_dir/libTapalNotifications.dylib"

case "$rid" in
  osx-arm64)
    architecture="arm64"
    ;;
  osx-x64)
    architecture="x86_64"
    ;;
  *)
    echo "The macOS notification bridge supports osx-arm64 and osx-x64, not $rid." >&2
    exit 2
    ;;
esac

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "The macOS notification bridge must be built on macOS." >&2
  exit 2
fi

sdk_path="$(xcrun --sdk macosx --show-sdk-path)"
clang_path="$(xcrun --sdk macosx --find clang)"
mkdir -p "$output_dir"

"$clang_path" \
  -fobjc-arc \
  -fblocks \
  -dynamiclib \
  -arch "$architecture" \
  -mmacosx-version-min=13.0 \
  -isysroot "$sdk_path" \
  -framework Foundation \
  -framework UserNotifications \
  -Wl,-install_name,@rpath/libTapalNotifications.dylib \
  -o "$output_file" \
  "$source_file"

codesign --force --sign - "$output_file"
codesign --verify --strict "$output_file"
echo "Built macOS notification bridge: $output_file"
