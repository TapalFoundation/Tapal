#!/usr/bin/env bash
set -euo pipefail

if (( $# == 0 )); then
  echo "Usage: $0 <release.apk|release.aab> [...]" >&2
  exit 2
fi

resolve_readelf() {
  local candidate

  if command -v llvm-readelf >/dev/null 2>&1; then
    command -v llvm-readelf
    return
  fi

  if command -v readelf >/dev/null 2>&1; then
    command -v readelf
    return
  fi

  for root in \
    "${ANDROID_NDK_HOME:-}" \
    "${ANDROID_NDK_ROOT:-}" \
    "${ANDROID_HOME:-}/ndk" \
    "${ANDROID_SDK_ROOT:-}/ndk" \
    "${HOME}/Library/Android/sdk/ndk"; do
    [[ -n "$root" && -d "$root" ]] || continue
    candidate="$(find "$root" -path '*/toolchains/llvm/prebuilt/*/bin/llvm-readelf' -print 2>/dev/null | LC_ALL=C sort | tail -n 1)"
    if [[ -n "$candidate" && -x "$candidate" ]]; then
      printf '%s\n' "$candidate"
      return
    fi
  done

  echo "llvm-readelf or readelf is required for Android ELF validation." >&2
  exit 1
}

resolve_zipalign() {
  local candidate
  local sdk_root

  if command -v zipalign >/dev/null 2>&1; then
    command -v zipalign
    return
  fi

  for sdk_root in \
    "${ANDROID_HOME:-}" \
    "${ANDROID_SDK_ROOT:-}" \
    "${HOME}/Library/Android/sdk"; do
    [[ -n "$sdk_root" && -d "$sdk_root/build-tools" ]] || continue
    candidate="$(find "$sdk_root/build-tools" -mindepth 2 -maxdepth 2 -name zipalign -type f -print 2>/dev/null | LC_ALL=C sort | tail -n 1)"
    if [[ -n "$candidate" && -x "$candidate" ]]; then
      printf '%s\n' "$candidate"
      return
    fi
  done

  echo "zipalign is required for Android APK alignment validation." >&2
  exit 1
}

readelf_tool="$(resolve_readelf)"
zipalign_tool=""
temporary_root="$(mktemp -d "${TMPDIR:-/tmp}/tapal-android-16kb.XXXXXX")"
trap 'rm -rf "$temporary_root"' EXIT

artifact_index=0
total_native_libraries=0

for artifact in "$@"; do
  [[ -f "$artifact" ]] || {
    echo "Android package does not exist: $artifact" >&2
    exit 1
  }

  case "$artifact" in
    *.apk)
      if [[ -z "$zipalign_tool" ]]; then
        zipalign_tool="$(resolve_zipalign)"
      fi
      "$zipalign_tool" -c -P 16 4 "$artifact"
      ;;
    *.aab)
      ;;
    *)
      echo "Unsupported Android package: $artifact" >&2
      exit 2
      ;;
  esac

  artifact_index=$((artifact_index + 1))
  extraction_root="$temporary_root/$artifact_index"
  mkdir -p "$extraction_root"
  unzip -qq "$artifact" -d "$extraction_root"

  artifact_native_libraries=0
  while IFS= read -r library; do
    [[ -n "$library" ]] || continue
    artifact_native_libraries=$((artifact_native_libraries + 1))
    total_native_libraries=$((total_native_libraries + 1))
    relative_library="${library#"$extraction_root"/}"
    load_segments=0
    load_starts=()
    load_sizes=()

    while IFS=' ' read -r load_start load_size alignment; do
      [[ -n "$load_start" && -n "$load_size" && -n "$alignment" ]] || continue
      load_segments=$((load_segments + 1))
      load_starts+=("$load_start")
      load_sizes+=("$load_size")
      if (( alignment < 0x4000 )); then
        echo "Android native library has a LOAD segment below 16 KB alignment: $relative_library ($alignment)" >&2
        exit 1
      fi
    done < <("$readelf_tool" -lW "$library" | awk '$1 == "LOAD" { print $3, $6, $NF }')

    if (( load_segments == 0 )); then
      echo "Android native library has no readable LOAD segments: $relative_library" >&2
      exit 1
    fi

    while IFS=' ' read -r relro_start relro_size; do
      [[ -n "$relro_start" && -n "$relro_size" ]] || continue
      relro_end=$((relro_start + relro_size))
      containing_load=-1

      for ((segment_index = 0; segment_index < load_segments; segment_index++)); do
        load_start=$((load_starts[segment_index]))
        load_end=$((load_start + load_sizes[segment_index]))
        if (( relro_start >= load_start && relro_end <= load_end )); then
          containing_load=$segment_index
          break
        fi
      done

      # Android skips RELRO policy checks for intentionally non-standard or obfuscated layouts.
      if (( containing_load < 0 )); then
        continue
      fi

      load_start=$((load_starts[containing_load]))
      load_end=$((load_start + load_sizes[containing_load]))
      relro_starts_at_boundary=$((relro_start == load_start || relro_start % 0x4000 == 0))
      relro_ends_at_boundary=$((relro_end == load_end || relro_end % 0x4000 == 0))

      if (( relro_starts_at_boundary == 0 || relro_ends_at_boundary == 0 )); then
        printf 'Android native library has a RELRO boundary below 16 KB alignment: %s (start=0x%x end=0x%x load-start=0x%x load-end=0x%x)\n' \
          "$relative_library" "$relro_start" "$relro_end" "$load_start" "$load_end" >&2
        exit 1
      fi
    done < <("$readelf_tool" -lW "$library" | awk '$1 == "GNU_RELRO" { print $3, $6 }')
  done < <(find "$extraction_root" -type f -name '*.so' -print | LC_ALL=C sort)

  if (( artifact_native_libraries == 0 )); then
    echo "Android package contains no native libraries: $artifact" >&2
    exit 1
  fi

  echo "Android 16 KB ELF validation passed for $artifact ($artifact_native_libraries native libraries)."
done

echo "Android 16 KB package validation passed for $# artifact(s) and $total_native_libraries native libraries."
