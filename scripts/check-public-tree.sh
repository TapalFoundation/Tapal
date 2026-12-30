#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -gt 1 ]; then
  echo "Usage: $0 [tree-root]" >&2
  exit 2
fi

if [ -n "${1:-}" ]; then
  target_root="$1"
else
  default_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
  target_root="$default_root"
fi
if [ ! -d "$target_root" ]; then
  echo "Public tree root does not exist: $target_root" >&2
  exit 2
fi

root="$(cd "$target_root" && pwd)"
cd "$root"

failed=0

required_paths=(
  LICENSE
  LICENSES/Apache-2.0.txt
  REUSE.toml
  README.md
  CONTRIBUTING.md
  CODE_OF_CONDUCT.md
  SECURITY.md
  PRIVACY.md
  SUPPORT.md
  GOVERNANCE.md
  MAINTAINERS.md
  NOTICE
  DCO
  .github/CODEOWNERS
  .github/workflows/ci.yml
  .github/workflows/security-analysis.yml
  .github/workflows/open-source-compliance.yml
  .github/workflows/supply-chain-release.yml
)

missing_required_paths=()
for path in "${required_paths[@]}"; do
  if [ ! -e "$path" ]; then
    missing_required_paths+=("$path")
  fi
done

print_matches() {
  local title="$1"
  shift
  local -a matches=("$@")
  local count="${#matches[@]}"

  if [ "$count" -eq 0 ]; then
    return
  fi

  failed=1
  echo "$title ($count)"
  local index=0
  for path in "${matches[@]}"; do
    if [ "$index" -ge 40 ]; then
      echo "  ... $((count - index)) more"
      break
    fi

    echo "  $path"
    index=$((index + 1))
  done
}

local_files=()
for path in \
  ".mcp.json" \
  ".codex/config.toml" \
  ".claude/settings.local.json" \
  "sent_email_categorization.json" \
  "delete_empty_ids.json" \
  "delete_newsletter_ids.json"; do
  if [ -e "$path" ]; then
    local_files+=("$path")
  fi
done

# File names and text-secret patterns cannot review screenshot pixels, EXIF
# metadata or publication rights. Hold the historical capture directory until
# its exact contents receive a separate private file-by-file disposition.
historical_image_evidence=()
# A process substitution would hide find's exit status. Keep a private NUL-safe
# inventory and fail closed if any part of the tree could not be inspected.
historical_image_scan_file="$(mktemp)"
trap 'rm -f "$historical_image_scan_file"' EXIT
# Find the complete path regardless of component case and entry type. A
# symlink at any parent hides its descendants from find's default walk, so
# hold that alias as well instead of reporting a clean public tree.
if ! find . -mindepth 1 \
  \( -ipath './docs/release/evidence/images' \
     -o \( -type l \
       \( -ipath './docs' -o -ipath './docs/release' \
          -o -ipath './docs/release/evidence' \) \) \) \
  -print0 > "$historical_image_scan_file"; then
  historical_image_evidence+=("Historical image path scan failed or was incomplete")
fi
# An empty NUL record marks a complete read; find never emits an empty path.
# If the inventory cannot be read through that marker, hold the tree too.
printf '\0' >> "$historical_image_scan_file"
historical_image_scan_complete=0
while IFS= read -r -d '' path; do
  if [ -z "$path" ]; then
    historical_image_scan_complete=1
    break
  fi
  historical_image_evidence+=("${path#./}")
done < "$historical_image_scan_file"
if [ "$historical_image_scan_complete" -ne 1 ]; then
  historical_image_evidence+=("Historical image path inventory could not be read completely")
fi
rm -f "$historical_image_scan_file"
trap - EXIT

generated_roots=()
for path in \
  "artifacts" \
  "TestResults"; do
  if [ -e "$path" ]; then
    generated_roots+=("$path")
  fi
done

search_roots=()
for path in src tests; do
  if [ -e "$path" ]; then
    search_roots+=("$path")
  fi
done

build_dirs=()
if [ "${#search_roots[@]}" -gt 0 ]; then
  while IFS= read -r path; do
    build_dirs+=("$path")
  done < <(
    find "${search_roots[@]}" \
      -type d \( -name bin -o -name obj -o -name dist \) \
      -prune -print 2>/dev/null | sort
  )
fi

nested_git_dirs=()
while IFS= read -r path; do
  nested_git_dirs+=("$path")
done < <(
  find . \
    -mindepth 2 \
    -name .git \
    -prune \
    -print 2>/dev/null | sort
)

mail_artifacts=()
while IFS= read -r path; do
  mail_artifacts+=("$path")
done < <(
  find . \
    \( -path "./artifacts" \
       -o -path "*/bin" \
       -o -path "*/obj" \) -prune \
    -o -type f \
    \( -name "*.eml" -o -name "*.emlx" -o -name "*.mbox" \) \
    -print | sort
)

excluded_files=()
while IFS= read -r -d '' path; do
  excluded_files+=("$path")
done < <(
  find . \
    \( -type d \( -name .git -o -name artifacts -o -name TestResults \
       -o -name bin -o -name obj -o -name dist -o -name node_modules \) -prune \) \
    -o -type f \
    \( -name .mcp.json -o -name .env -o -name '.env.*' \
       -o -name .DS_Store -o -name sent_email_categorization.json \
       -o -name delete_empty_ids.json -o -name delete_newsletter_ids.json \
       -o -name '*.pem' -o -name '*.p12' -o -name '*.pfx' \
       -o -name '*.p8' -o -name '*.key' -o -name '*.jks' -o -name '*.keystore' \
       -o -name '*.mobileprovision' -o -name '*.user' -o -name '*.suo' \
       -o -name '*.nupkg' -o -name '*.snupkg' \) \
    -print0
)

private_directories=()
while IFS= read -r -d '' path; do
  private_directories+=("$path")
done < <(
  find . -type d -name .git -prune -o -type d \
    \( -name .codex -o -name .claude -o -name .vs \
       -o -name .vscode -o -name .idea -o -name node_modules \
       -o -name artifacts -o -name TestResults -o -name bin \
       -o -name obj -o -name dist \) \
    -print0 -prune
)

set +u
print_matches "Required open-source governance or supply-chain files are missing" "${missing_required_paths[@]}"
print_matches "Local/private config or mail cleanup files must not ship" "${local_files[@]}"
print_matches "Historical platform images need private review before public export" "${historical_image_evidence[@]}"
print_matches "Generated dependency/output roots must not ship" "${generated_roots[@]}"
print_matches "Generated build directories must not ship" "${build_dirs[@]}"
print_matches "Nested Git metadata must not ship" "${nested_git_dirs[@]}"
print_matches "Raw mail artifacts must not ship" "${mail_artifacts[@]}"
print_matches "Ignored local settings, environment, signing, or package files must not ship" "${excluded_files[@]}"
print_matches "Private configuration or dependency directories must not ship" "${private_directories[@]}"
set -u

if [ "$failed" -eq 0 ]; then
  echo "Public tree hygiene check passed."
else
  echo "Public tree hygiene check failed. Remove or publish from a clean export that excludes these paths."
fi

exit "$failed"
