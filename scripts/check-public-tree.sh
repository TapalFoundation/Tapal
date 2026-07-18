#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -gt 1 ]; then
  echo "Usage: $0 [tree-root]" >&2
  exit 2
fi

default_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
target_root="${1:-$default_root}"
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
    -type d \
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

set +u
print_matches "Required open-source governance or supply-chain files are missing" "${missing_required_paths[@]}"
print_matches "Local/private config or mail cleanup files must not ship" "${local_files[@]}"
print_matches "Generated dependency/output roots must not ship" "${generated_roots[@]}"
print_matches "Generated build directories must not ship" "${build_dirs[@]}"
print_matches "Nested Git metadata must not ship" "${nested_git_dirs[@]}"
print_matches "Raw mail artifacts must not ship" "${mail_artifacts[@]}"
set -u

if [ "$failed" -eq 0 ]; then
  echo "Public tree hygiene check passed."
else
  echo "Public tree hygiene check failed. Remove or publish from a clean export that excludes these paths."
fi

exit "$failed"
