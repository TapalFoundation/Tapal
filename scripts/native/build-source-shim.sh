#!/usr/bin/env bash
# Called by build/Tapal.SourceNative.targets. Uses installed toolchains only.
set -euo pipefail
fail() { echo "Tapal source shim: $*" >&2; exit 2; }
[[ $# == 3 ]] || fail 'expected platform, target and output path'
platform="$1"; target="$2"; output="$3"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
source_file="$root/src/Tapal.Platform/Native/Source/tapal_source.c"
header_file="$root/src/Tapal.Platform/Native/Source/tapal_source.h"
apple_sound_file="$root/src/Tapal.Platform/Native/Source/tapal_notification_sound_assets.m"
members_file="$root/src/Tapal.Platform/Native/Source/tapal_recovery_members.c"
namespace_file="$root/src/Tapal.Platform/Native/Source/tapal_recovery_namespace.c"
input_guard="$root/scripts/native/verify-source-native-inputs.py"
framework_root="${TAPAL_SOURCE_FRAMEWORK_ROOT:-}"
native_root="${TAPAL_SOURCE_SQLCIPHER_ROOT:-}"
[[ "$framework_root" == /* && "$native_root" == /* ]] || fail 'select canonical InnvtFrameworkRoot and InnvtSqlCipherNativeRoot (producer RUNROOT)'
static_source="$framework_root/scripts/native/sqlcipher/innvt_sqlite_static_exports.c"
[[ -f "$source_file" && -f "$header_file" && -f "$members_file" && -f "$namespace_file" && -f "$input_guard" ]] || fail 'qualified native source/header/guard is missing'
command -v python3 >/dev/null || fail 'Python 3 is required for actual producer input correspondence'
[[ "$output" == /* ]] || fail 'output must be an absolute intermediate path'
host="$(uname -s)"; host_arch="$(uname -m)"
compiler=""; archiver=""; sdk=""; extra_input=""; selected_native_minimum=""; helper_minimum=""
compile=(-std=c11 -O2 -g0 -fPIC -fvisibility=hidden -Wall -Wextra -Werror "-ffile-prefix-map=$root=.")
link=()
case "$platform:$target" in
  desktop:osx-arm64|desktop:osx-x64)
    [[ "$host" == Darwin ]] || fail 'macOS output requires a macOS/Xcode build host'
    command -v xcrun >/dev/null || fail 'install/select Xcode command-line tools (xcrun missing)'
    sdk="$(xcrun --sdk macosx --show-sdk-path)" || fail 'macOS SDK unavailable; select an installed, licensed Xcode'
    compiler="$(xcrun --sdk macosx --find clang)" || fail 'Xcode clang unavailable'
    architecture=arm64; [[ "$target" == osx-x64 ]] && architecture=x86_64
    minimum="${TAPAL_SOURCE_MIN_VERSION:-}"
    [[ -z "$minimum" || "$minimum" =~ ^[0-9]+(\.[0-9]+){0,2}$ ]] || fail 'invalid macOS minimum version'
    helper_minimum="$minimum"
    compile+=(-arch "$architecture" -isysroot "$sdk")
    link=(-dynamiclib -Wl,-install_name,@rpath/libtapal_source.dylib)
    ;;
  desktop:linux-x64|desktop:linux-arm64)
    [[ "$host" == Linux ]] || fail 'Linux output requires a Linux build host'
    architecture=x86_64; [[ "$target" == linux-arm64 ]] && architecture=aarch64
    if [[ "$host_arch" != "$architecture" && !( "$host_arch" == arm64 && "$architecture" == aarch64 ) ]]; then
      [[ -n "${TAPAL_SOURCE_CC:-}" && -n "${TAPAL_SOURCE_SYSROOT:-}" ]] || fail 'Linux cross-architecture builds require TapalSourceCompiler and TapalSourceSysroot'
    fi
    compiler="${TAPAL_SOURCE_CC:-cc}"
    compiler="$(command -v "$compiler")" || fail 'C compiler missing; install one or set TapalSourceCompiler'
    machine="$("$compiler" -dumpmachine)"
    [[ "$machine" == "$architecture"-* ]] || fail "compiler target $machine does not match $target; select a target-specific compiler"
    sdk="${TAPAL_SOURCE_SYSROOT:-}"
    if [[ -n "$sdk" ]]; then
      [[ -d "$sdk" ]] || fail 'TapalSourceSysroot does not exist'
      compile+=("--sysroot=$sdk")
    fi
    link=(-shared -Wl,-soname,libtapal_source.so -Wl,-z,relro -Wl,-z,now)
    ;;
  android:arm64-v8a|android:armeabi-v7a|android:x86|android:x86_64)
    ndk="${TAPAL_SOURCE_NDK:-}"
    [[ -f "$ndk/source.properties" ]] || fail 'set an installed Android NDK directory'
    case "$host" in
      Darwin) tag=darwin-x86_64 ;;
      Linux)
        [[ "$host_arch" == x86_64 ]] || fail 'Android NDK packaging requires its supported Linux x86_64 build host'
        tag=linux-x86_64 ;;
      *) fail 'Android builds require macOS/Linux' ;;
    esac
    case "$target" in
      arm64-v8a) triple=aarch64-linux-android ;;
      armeabi-v7a) triple=armv7a-linux-androideabi ;;
      x86) triple=i686-linux-android ;;
      x86_64) triple=x86_64-linux-android ;;
    esac
    android_minimum="${TAPAL_SOURCE_ANDROID_MIN_API:-31}"
    [[ "$android_minimum" == 24 || "$android_minimum" == 31 ]] || fail 'select an admitted Android native minimum (24 or 31)'
    selected_native_minimum="$android_minimum.0"
    compiler="$ndk/toolchains/llvm/prebuilt/$tag/bin/${triple}${android_minimum}-clang"
    [[ -x "$compiler" ]] || fail "NDK compiler missing: $compiler (selected API required)"
    extra_input="$ndk/source.properties"
    link=(-shared -Wl,-soname,libtapal_source.so -Wl,-z,relro -Wl,-z,now -Wl,-z,max-page-size=16384 -Wl,-z,common-page-size=16384)
    ;;
  ios:ios-arm64|ios:iossimulator-arm64|ios:iossimulator-x64)
    [[ "$host" == Darwin ]] || fail 'iOS output requires the Mac/Xcode build host'
    command -v xcrun >/dev/null || fail 'install/select Xcode command-line tools (xcrun missing)'
    if [[ -n "${TAPAL_SOURCE_DEVELOPER:-}" ]]; then export DEVELOPER_DIR="$TAPAL_SOURCE_DEVELOPER"; fi
    sdk_name=iphoneos; architecture=arm64; suffix=""
    if [[ "$target" == iossimulator-* ]]; then sdk_name=iphonesimulator; suffix=-simulator; fi
    [[ "$target" == iossimulator-x64 ]] && architecture=x86_64
    compiler="$(xcrun --sdk "$sdk_name" --find clang)" || fail 'selected iOS SDK clang is unavailable'
    archiver="$(xcrun --sdk "$sdk_name" --find libtool)" || fail 'selected iOS SDK libtool is unavailable'
    sdk="${TAPAL_SOURCE_SYSROOT:-}"
    [[ -d "$sdk" ]] || fail 'iOS SDK was not resolved by the .NET workload; select a licensed Xcode'
    minimum="${TAPAL_SOURCE_MIN_VERSION:-15.0}"
    [[ "$minimum" =~ ^[0-9]+(\.[0-9]+){0,2}$ ]] || fail 'invalid iOS minimum version'
    helper_minimum="$minimum"
    selected_native_minimum="${TAPAL_SOURCE_SQLCIPHER_IOS_MIN_VERSION:-18.0}"
    [[ "$selected_native_minimum" == 15.0 || "$selected_native_minimum" == 16.0 || "$selected_native_minimum" == 18.0 ]] || fail 'select an admitted iOS native minimum (15.0, 16.0 or 18.0)'
    compile+=(-target "$architecture-apple-ios$minimum$suffix" -isysroot "$sdk")
    ;;
  *) fail "unsupported platform/target $platform:$target (Windows historical native/helper producer remains unqualified)" ;;
esac
[[ -x "$compiler" ]] || fail "compiler is unavailable: $compiler"
if [[ "$platform:$target" == desktop:osx-* || "$platform" == ios ]]; then
  [[ -f "$apple_sound_file" ]] || fail 'Apple notification sound source is missing'
  link+=(-framework Foundation)
fi
mkdir -p "$(dirname "$output")"
temporary="$(mktemp -d "$(dirname "$output")/.tapal-source.XXXXXX")"
trap 'rm -rf "$temporary"' EXIT
config="$output.build-config"
guard_args=(--framework-root "$framework_root" --run-root "$native_root" --platform "$platform" --target "$target" --minimum-version "$selected_native_minimum" --helper-minimum-version "$helper_minimum" --snapshot "$temporary/native-inputs.json")
python3 "$input_guard" "${guard_args[@]}"
if [[ "$platform:$target" == desktop:osx-* ]]; then
  # The same captured input authority resolves the standalone default and
  # validates an explicit helper floor; no independent macOS default lives here.
  minimum="$(python3 - "$temporary/native-inputs.json" <<'PY'
import json, sys
with open(sys.argv[1], "rb") as stream:
    print(json.load(stream)["helperMinimumVersion"])
PY
)"
  compile+=("-mmacosx-version-min=$minimum")
fi
compile+=(-I "$native_root/amalgamation" -I "$root/src/Tapal.Platform/Native/Source" -I "$framework_root/scripts/native/sqlcipher" "-ffile-prefix-map=$framework_root=innvt")
# Actual generated-header, engine artifact and all compiled input hashes join the
# existing compiler/options ledger. No second engine source is compiled here.
# Compiler identity/options and toolchain updates participate in incremental checks.
{
  printf '%s\n' "$platform" "$target" "$compiler" "$archiver" "$sdk" "${compile[@]}" "${link[@]}"
  cat "$temporary/native-inputs.json"
  "$compiler" --version
  [[ -z "$extra_input" ]] || cat "$extra_input"
  if [[ -f "$sdk/SDKSettings.json" ]]; then cat "$sdk/SDKSettings.json"; fi
} > "$temporary/build-config"
if [[ -f "$output" && -f "$config" && "$output" -nt "$source_file" && "$output" -nt "$header_file" && ( "$platform" != ios && "$target" != osx-* || "$output" -nt "$apple_sound_file" ) && "$output" -nt "${BASH_SOURCE[0]}" && "$output" -nt "$compiler" && ( -z "$archiver" || "$output" -nt "$archiver" ) ]] && cmp -s "$config" "$temporary/build-config"; then
  python3 "$input_guard" "${guard_args[@]}" --verify
  exit 0
fi
if [[ "$platform" == ios ]]; then
  "$compiler" "${compile[@]}" -c "$source_file" -o "$temporary/tapal_source.o"
  "$compiler" "${compile[@]}" -c "$members_file" -o "$temporary/tapal_recovery_members.o"
  "$compiler" "${compile[@]}" -c "$namespace_file" -o "$temporary/tapal_recovery_namespace.o"
  "$compiler" "${compile[@]}" -c "$static_source" -o "$temporary/innvt_sqlite_static_exports.o"
  "$compiler" -fobjc-arc "${compile[@]}" -c "$apple_sound_file" -o "$temporary/tapal_notification_sound_assets.o"
  ZERO_AR_DATE=1 "$archiver" -static -o "$temporary/library" \
    "$temporary/tapal_source.o" "$temporary/tapal_recovery_members.o" \
    "$temporary/tapal_recovery_namespace.o" "$temporary/innvt_sqlite_static_exports.o" \
    "$temporary/tapal_notification_sound_assets.o"
else
  if [[ "$platform:$target" == desktop:osx-* ]]; then
    "$compiler" -fobjc-arc "${compile[@]}" "${link[@]}" \
      "$source_file" "$members_file" "$namespace_file" "$apple_sound_file" -o "$temporary/library"
  else
    "$compiler" "${compile[@]}" "${link[@]}" "$source_file" "$members_file" "$namespace_file" -o "$temporary/library"
  fi
  if [[ "$platform:$target" == desktop:osx-* ]]; then
    /usr/bin/codesign --force --sign - --timestamp=none "$temporary/library"
  fi
fi
python3 "$input_guard" "${guard_args[@]}" --verify
mv -f "$temporary/library" "$output"
mv -f "$temporary/build-config" "$config"
