#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
avalonia_version="${TAPAL_AVALONIA_NATIVE_VERSION:-}"

if [[ -z "$avalonia_version" && -f "$root/Directory.Packages.props" ]]; then
  avalonia_version="$(
    sed -n 's/.*PackageVersion Include="Avalonia" Version="\([^"]*\)".*/\1/p' "$root/Directory.Packages.props" |
      head -1
  )"
fi

avalonia_version="${avalonia_version:-11.3.16}"
work_root="${TAPAL_AVALONIA_NATIVE_WORKDIR:-${TMPDIR:-/tmp}/tapal-avalonia-native-$avalonia_version}"
source_dir="$work_root/Avalonia-$avalonia_version"
derived_data="$work_root/DerivedData"
patch_dir="$root/patches/avalonia-native"
output_dir="$root/artifacts/native/avalonia/$avalonia_version"
output_dylib="$output_dir/libAvaloniaNative.dylib"

patch_files=()
while IFS= read -r patch_file; do
  patch_files+=("$patch_file")
done < <(find "$patch_dir" -maxdepth 1 -name '*.patch' -type f | sort)

if [[ "${#patch_files[@]}" == "0" ]]; then
  echo "No Avalonia Native patches found in: $patch_dir" >&2
  exit 2
fi

mkdir -p "$work_root" "$output_dir"

if [[ ! -d "$source_dir/.git" ]]; then
  git clone --depth 1 --branch "$avalonia_version" https://github.com/AvaloniaUI/Avalonia "$source_dir"
fi

git -C "$source_dir" submodule update --init --depth 1 external/Numerge

for patch_file in "${patch_files[@]}"; do
  if git -C "$source_dir" apply --recount --reverse --check "$patch_file" >/dev/null 2>&1; then
    echo "Avalonia Native patch is already applied: $(basename "$patch_file")"
  elif git -C "$source_dir" apply --recount --check "$patch_file" >/dev/null 2>&1; then
    git -C "$source_dir" apply --recount "$patch_file"
  else
    echo "Avalonia Native patch does not apply cleanly to $source_dir: $patch_file" >&2
    exit 1
  fi
done

installed_sdk="$(dotnet --version)"
perl -0pi -e "s/\"version\"\\s*:\\s*\"[^\"]+\"/\"version\": \"$installed_sdk\"/; s/\"rollForward\"\\s*:\\s*\"[^\"]+\"/\"rollForward\": \"latestMajor\"/" "$source_dir/global.json"

DOTNET_ROLL_FORWARD=Major bash "$source_dir/native/Avalonia.Native/generate-headers.sh"

xcodebuild \
  -project "$source_dir/native/Avalonia.Native/src/OSX/Avalonia.Native.OSX.xcodeproj" \
  -scheme Avalonia.Native.OSX \
  -configuration Release \
  -derivedDataPath "$derived_data" \
  build

cp "$derived_data/Build/Products/Release/libAvalonia.Native.OSX.dylib" "$output_dylib"
codesign --force --sign - "$output_dylib"

echo "Created patched Avalonia Native dylib: $output_dylib"
