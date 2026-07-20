#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -ne 1 ]; then
  echo "Usage: $0 <ios-build-log>" >&2
  exit 2
fi

log="$1"

fail() {
  echo "iOS trim diagnostic check failed: $*" >&2
  exit 1
}

[ -f "$log" ] || fail "build log does not exist: $log"

linker_warnings="$(grep -E 'warning IL[0-9]+:' "$log" || true)"
[ -n "$linker_warnings" ] || fail "expected the two documented upstream IL2104 diagnostics"

unexpected="$({
  printf '%s\n' "$linker_warnings" |
    grep -Ev "warning IL2104: Assembly '(BouncyCastle\\.Cryptography|Microsoft\\.Data\\.Sqlite)' produced trim warnings\\."
} || true)"

if [ -n "$unexpected" ]; then
  printf '%s\n' "$unexpected" >&2
  fail "the build emitted an unapproved linker diagnostic"
fi

for assembly in BouncyCastle.Cryptography Microsoft.Data.Sqlite; do
  if ! printf '%s\n' "$linker_warnings" |
    grep -q "warning IL2104: Assembly '$assembly' produced trim warnings\."; then
    fail "the expected $assembly IL2104 diagnostic was not present"
  fi
done

grep -q 'Build succeeded\.' "$log" || fail "the iOS build did not succeed"
grep -Eq '^[[:space:]]*2 Warning\(s\)' "$log" || fail "the final warning count was not exactly two"
grep -Eq '^[[:space:]]*0 Error\(s\)' "$log" || fail "the final error count was not zero"

echo "iOS trim diagnostic check passed (2 documented upstream warnings, 0 errors)."
