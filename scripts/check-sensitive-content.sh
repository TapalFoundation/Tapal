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
  echo "Sensitive-content scan root does not exist: $target_root" >&2
  exit 2
fi

root="$(cd "$target_root" && pwd)"
cd "$root"

labels=(
  "private key block"
  "AWS access key"
  "GitHub token"
  "OpenAI API key"
  "Google API key"
  "Slack token"
  "Stripe secret key"
  "JWT bearer token"
  "Azure storage account key"
  "literal credential assignment"
)

patterns=(
  "-----BEGIN (RSA |DSA |EC |OPENSSH |PGP )?PRIVATE KEY-----"
  "(A3T[A-Z0-9]|AKIA|ASIA)[A-Z0-9]{16}"
  "gh[pousr]_[A-Za-z0-9_]{30,}"
  "sk-(proj-)?[A-Za-z0-9_-]{32,}"
  "AIza[0-9A-Za-z_-]{35}"
  "xox[baprs]-[A-Za-z0-9-]{20,}"
  "(sk|rk)_(live|test)_[0-9A-Za-z]{24,}"
  "eyJ[A-Za-z0-9_-]{20,}\\.[A-Za-z0-9_-]{20,}\\.[A-Za-z0-9_-]{20,}"
  "AccountKey=[A-Za-z0-9+/=]{40,}"
  "(access[_-]?token|refresh[_-]?token|client[_-]?secret|api[_-]?key|password|secret)[[:space:]]*[:=][[:space:]]*[\"']?[A-Za-z0-9_./+=-]{24,}"
)

finding_count=0
printed_findings=0
finding_limit=80

report_finding() {
  local file="$1"
  local line="$2"
  local label="$3"

  if [ "$finding_count" -eq 0 ]; then
    echo "Potential sensitive content detected:"
  fi

  finding_count=$((finding_count + 1))
  if [ "$printed_findings" -lt "$finding_limit" ]; then
    echo "  $file:$line: $label"
    printed_findings=$((printed_findings + 1))
  fi
}

while IFS= read -r -d '' file; do
  for index in "${!labels[@]}"; do
    while IFS= read -r match; do
      [ -z "$match" ] && continue
      line_number="${match%%:*}"
      report_finding "${file#./}" "$line_number" "${labels[$index]}"
    done < <(LC_ALL=C grep -nE "${patterns[$index]}" "$file" 2>/dev/null || true)
  done
done < <(
  find . \
    \( -path "./.git" \
       -o -path "./.gitleaks.toml" \
       -o -path "./.local" \
       -o -path "./Library" \
       -o -path "./artifacts" \
       -o -path "./TestResults" \
       -o -path "*/bin" \
       -o -path "*/obj" \
       -o -path "*/dist" \) -prune \
    -o -type f \
    \( -name "*.cs" \
       -o -name "*.axaml" \
       -o -name "*.csproj" \
       -o -name "*.props" \
       -o -name "*.targets" \
       -o -name "*.slnx" \
       -o -name "*.json" \
       -o -name "*.md" \
       -o -name "*.yml" \
       -o -name "*.yaml" \
       -o -name "*.sh" \
       -o -name "*.ts" \
       -o -name "*.tsx" \
       -o -name "*.js" \
       -o -name "*.mjs" \
       -o -name "*.cjs" \
       -o -name "*.jxa" \
       -o -name "*.xml" \
       -o -name "*.config" \
       -o -name "*.toml" \
       -o -name "*.env" \
       -o -name ".env" \
       -o -name ".npmrc" \
       -o -name ".gitignore" \
       -o -name ".gitattributes" \
       -o -name "Dockerfile" \) \
    -print0
)

if [ "$finding_count" -eq 0 ]; then
  echo "Sensitive content check passed."
  exit 0
fi

if [ "$finding_count" -gt "$printed_findings" ]; then
  echo "  ... $((finding_count - printed_findings)) more"
fi

echo "Sensitive content check failed. Replace real secrets with placeholders and keep mailbox data out of public fixtures."
exit 1
