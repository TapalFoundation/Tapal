#!/usr/bin/env bash
# Innvt Ecosystem Zero-Leak Pre-Push Guard (Fail-Closed)
# Owner: Category 6 — GitHub Engineer (InnvtFoundation/Innvt-GitHub-Governance :: templates/pre-push-zero-leak.sh)
# Policy: ZERO Server/, SharedServices/, Private Framework source, libava_mobile_ffi.*,
#         Handover/, _private/, signing keys, .env, or secrets may ever leak to GitHub.
#
# Install per-repo:   cp pre-push-zero-leak.sh .git/hooks/pre-push && chmod +x .git/hooks/pre-push
# Install globally:   git config --global core.hooksPath <path-to-Innvt-GitHub-Governance>/templates/hooks
# Bypass policy:      --no-verify is STRICTLY PROHIBITED across all Innvt workspaces.

set -euo pipefail

remote_name="${1:-}"
remote_url="${2:-}"
repo_root="$(git rev-parse --show-toplevel 2>/dev/null || pwd)"
zero_sha="0000000000000000000000000000000000000000"

if [[ -z "$remote_url" && -n "$remote_name" ]]; then
  remote_url="$(git remote get-url --push "$remote_name" 2>/dev/null || true)"
fi

# 1. Hard-block unauthorized, cross-company, or stale remotes
if [[ "$remote_url" =~ (CyberionHelix|CyberionVanguard|CyberionAtlas|CyberionCognito|CyberionImmerse|CyberionNexus|CyberionHorizon|CyberionMarketplace|CyberionSoft|CyberionCore|github\.com-cyberionsoft|github-cyb) ]]; then
  echo "[ZERO-LEAK BLOCK] Push blocked: cross-company Cyberion remote detected ($remote_url)." >&2
  exit 1
fi

if [[ "$remote_url" =~ InnvtFoundation/Jovith(\.git)?$ ]]; then
  echo "[ZERO-LEAK BLOCK] Push blocked: deprecated PUBLIC repo InnvtFoundation/Jovith is permanently blocked." >&2
  exit 1
fi

if [[ "$remote_url" =~ (github\.com|github-innvt)[:/]Kanakkupilla/ ]]; then
  echo "[ZERO-LEAK BLOCK] Push blocked: stale org 'Kanakkupilla/*' — use KanakkupillaFoundation/* (OSS) or InnvtFoundation/Kanakkupilla-{Server,Tools} (Private)." >&2
  exit 1
fi

if [[ "$remote_url" =~ (github\.com|github-innvt)[:/]innvt/Innvt(\.git)?$ ]]; then
  echo "[ZERO-LEAK BLOCK] Push blocked: stale org 'innvt/Innvt' — use InnvtFoundation/Innvt.git." >&2
  exit 1
fi

if [[ "$remote_url" =~ (github\.com|github-innvt)[:/]BrahmandFoundation/ ]]; then
  echo "[ZERO-LEAK BLOCK] Push blocked: 'BrahmandFoundation' is an unrelated third-party org — use TheBrahmandFoundation/*." >&2
  exit 1
fi

if [[ "$remote_url" =~ (github\.com|github-innvt)[:/]InnvtPrivate/ ]]; then
  echo "[ZERO-LEAK BLOCK] Push blocked: 'InnvtPrivate' org was dropped — use strictly-private InnvtFoundation/<private-repo>." >&2
  exit 1
fi

# 2. Classify local workspace and enforce strict per-zone remote allowlists
remote_url_lc="$(printf '%s' "$remote_url" | tr '[:upper:]' '[:lower:]')"
scan_mode="oss"

# 2a. External partner isolation: PuliyanmakkalShotokanKarate -> PuliyanmakkalFoundation/* ONLY
if [[ "$repo_root" =~ /PuliyanmakkalShotokanKarate(/|$) ]]; then
  if [[ ! "$remote_url" =~ (github\.com|github-innvt)[:/]PuliyanmakkalFoundation/ ]]; then
    echo "[ZERO-LEAK BLOCK] External partner workspace ($repo_root) may push ONLY to its dedicated private org PuliyanmakkalFoundation/* (got: $remote_url)!" >&2
    exit 1
  fi
  scan_mode="private"

# 2b. Category 2 strictly-private AI & OS: OmegaFoundation/{Omega,Ava,AvaCore} (+ Pi 5 for Omega) ONLY
elif [[ "$repo_root" =~ /Omega(/|$) ]]; then
  if [[ ! "$remote_url" =~ ((github\.com|github-innvt)[:/]OmegaFoundation/Omega(\.git)?$|omega\.tailead2ef\.ts\.net) ]]; then
    echo "[ZERO-LEAK BLOCK] Strictly-Private Omega workspace ($repo_root) may push ONLY to OmegaFoundation/Omega or Pi 5 omega.tailead2ef.ts.net (got: $remote_url)!" >&2
    exit 1
  fi
  scan_mode="private"

elif [[ "$repo_root" =~ /AvaCore(/|$) ]]; then
  if [[ ! "$remote_url" =~ (github\.com|github-innvt)[:/]OmegaFoundation/AvaCore(\.git)?$ ]]; then
    echo "[ZERO-LEAK BLOCK] Strictly-Private AvaCore workspace ($repo_root) may push ONLY to OmegaFoundation/AvaCore (got: $remote_url)!" >&2
    exit 1
  fi
  scan_mode="private"

elif [[ "$repo_root" =~ /Ava(/|$) ]]; then
  if [[ ! "$remote_url" =~ (github\.com|github-innvt)[:/]OmegaFoundation/Ava(\.git)?$ ]]; then
    echo "[ZERO-LEAK BLOCK] Strictly-Private Ava workspace ($repo_root) may push ONLY to OmegaFoundation/Ava (got: $remote_url)!" >&2
    exit 1
  fi
  scan_mode="private"

# 2c. Dedicated two-way isolation for Category 6 SnV Engineer (Innvt/Security workspace):
#     Allowed ONLY to strictly-private InnvtFoundation/Innvt-Security-SnV (NEVER public InnvtFoundation/Innvt or other repos).
elif [[ "$repo_root" =~ /Innvt/Security(/|$) ]]; then
  if [[ ! "$remote_url" =~ (github\.com|github-innvt)[:/]InnvtFoundation/Innvt-Security-SnV(\.git)?$ ]]; then
    echo "[ZERO-LEAK BLOCK] Strictly-Private SnV Security workspace ($repo_root) may push ONLY to InnvtFoundation/Innvt-Security-SnV (got: $remote_url)!" >&2
    exit 1
  fi
  scan_mode="private"

# 2d. Strictly-private Innvt core, *-Server, *-Tools, and Category 6/Management ops:
#     ONLY strictly-private repos under InnvtFoundation/* — EXPLICITLY blocking public InnvtFoundation/Innvt!
elif [[ "$repo_root" =~ /(Framework|SharedServices)(/|$) ]] \
     || [[ "$repo_root" =~ /Repositories/(Server|Tools|Management)(/|$) ]] \
     || [[ "$repo_root" =~ /Innvt/(Servers|GitHub|Deployment|DNS)(/|$) ]]; then
  if [[ "$remote_url_lc" =~ (github\.com|github-innvt)[:/]innvtfoundation/innvt(\.git)?$ ]]; then
    echo "[ZERO-LEAK BLOCK] Strictly-Private Innvt workspace ($repo_root) CANNOT push to PUBLIC repo InnvtFoundation/Innvt!" >&2
    exit 1
  fi
  if [[ ! "$remote_url" =~ (github\.com|github-innvt)[:/]InnvtFoundation/(Framework|SharedServices|(Tapal|Kanakkupilla|Aquavelle|Godha|Folium|Rashtreeya|Palma|Brahmand|Veillumina)-(Server|Tools)|Innvt-(Servers-Ops|GitHub-Governance|Deployment-Control|DNS-Control|Management)|dys_apiGateway|tpt_microService)(\.git)?$ ]]; then
    echo "[ZERO-LEAK BLOCK] Strictly-Private Innvt workspace ($repo_root) CANNOT push to unauthorized remote ($remote_url)!" >&2
    echo "  Allowed destination: strictly-private InnvtFoundation/<Framework|SharedServices|*-Server|*-Tools|Innvt-*-Ops|Innvt-Management> (NEVER InnvtFoundation/Innvt, Innvt-Security-SnV, or any Brand Foundation)." >&2
    exit 1
  fi
  scan_mode="private"

# 2e. Public OSS brand repos: each may push ONLY to its own Brand Foundation (or InnvtFoundation/Innvt for InnvtWebsite)
else
  expected_oss_re=""
  expected_oss_label=""
  if [[ "$repo_root" =~ /Tapal/Repositories/(App|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]TapalFoundation/'
    expected_oss_label='TapalFoundation/*'
  elif [[ "$repo_root" =~ /Kanakkupilla/Repositories/(App|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]KanakkupillaFoundation/'
    expected_oss_label='KanakkupillaFoundation/*'
  elif [[ "$repo_root" =~ /Aquavelle/Repositories/(App|Shared|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]AquavelleFoundation/'
    expected_oss_label='AquavelleFoundation/*'
  elif [[ "$repo_root" =~ /MinistersOfState/Repositories/(Game|App|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]MinistersOfStateFoundation/'
    expected_oss_label='MinistersOfStateFoundation/*'
  elif [[ "$repo_root" =~ /Brahmand/Repositories/(Engine|App|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]TheBrahmandFoundation/'
    expected_oss_label='TheBrahmandFoundation/*'
  elif [[ "$repo_root" =~ /Rashtreeya/Repositories/(App|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]RashtreeyaFoundation/'
    expected_oss_label='RashtreeyaFoundation/*'
  elif [[ "$repo_root" =~ /Palma/Repositories/(App|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]PalmaFoundation/'
    expected_oss_label='PalmaFoundation/*'
  elif [[ "$repo_root" =~ /Godha/Repositories/(App|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]GodhaFoundation/'
    expected_oss_label='GodhaFoundation/*'
  elif [[ "$repo_root" =~ /Folium/Repositories/(App|Website)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]FoliumFoundation/'
    expected_oss_label='FoliumFoundation/*'
  elif [[ "$repo_root" =~ /Veillumina/Repositories/(Website|App)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]VeilluminaFoundation/'
    expected_oss_label='VeilluminaFoundation/*'
  elif [[ "$repo_root" =~ /JiranKurian/Repositories/(Website|App)(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/](JiranKurianFoundation/|jirankurian/jirankurian\.in(\.git)?$)'
    expected_oss_label='JiranKurianFoundation/* or jirankurian/jirankurian.in'
  elif [[ "$repo_root" =~ /Innvt/Repositories/Home(/|$) ]]; then
    expected_oss_re='(github\.com|github-innvt)[:/]InnvtFoundation/Innvt(\.git)?$'
    expected_oss_label='InnvtFoundation/Innvt'
  fi

  if [[ -n "$expected_oss_re" && ! "$remote_url" =~ $expected_oss_re ]]; then
    echo "[ZERO-LEAK BLOCK] Public OSS workspace ($repo_root) may push ONLY to its own Brand Foundation ($expected_oss_label) — got: $remote_url!" >&2
    exit 1
  fi
  scan_mode="oss"
fi

# Collect ref updates from stdin
ref_updates=()
while IFS=' ' read -r local_ref local_sha remote_ref remote_sha; do
  [[ -z "${local_ref:-}" ]] && continue
  ref_updates+=("${local_ref} ${local_sha} ${remote_ref} ${remote_sha}")
done

if [[ "${#ref_updates[@]}" -eq 0 ]]; then
  exit 0
fi

# 3. Inspect every pushed commit range using Python for reliable path, size, and secret checks
python3 - "$scan_mode" "$zero_sha" "${ref_updates[@]}" <<'PY'
import re
import subprocess
import sys

scan_mode = sys.argv[1]
zero_sha = sys.argv[2]
updates = sys.argv[3:]

# Universal rules (blocked in BOTH Public OSS and Strictly-Private repos)
UNIVERSAL_PATH_RULES = [
    ("credential_ext", re.compile(r"(?i)\.(?:keystore|jks|p8|p12|pfx|pem|key|cer|der|mobileprovision|provisionprofile|kdbx)$")),
    ("live_env_file", re.compile(r"(?i)(?:^|/)\.env(?!(?:\.[A-Za-z0-9_-]+)*\.(?:example|sample|template)$)(?:\..+)?$")),
    ("private_staging_dir", re.compile(r"(?i)(?:^|/)_private(?:/|$)")),
    ("handover_dir", re.compile(r"(?i)(?:^|/)handovers?(?:/|$)")),
    ("secret_filename", re.compile(r"(?i)(?:^|/)(?:id_rsa(?:\.pub)?|id_ed25519|.*service[-_]?account.*\.json|credentials\.json|secrets?\.(?:json|ya?ml|toml|txt)|keystore\.properties|signing\.properties)$")),
]

# Additional rules strictly enforced on Public OSS repos
OSS_ONLY_PATH_RULES = [
    ("private_framework_source", re.compile(r"(?i)(?:^|/)(?:Dependencies/InnvtFramework|Innvt\.Framework\.(?:Core|Design|Avalonia|AI\.Ava|Platform|Profile|Calendar|Chat|Modules)|Innvt\.Framework\.slnx|eng/Consumer\.props|eng/Ava\.Native\.MacosPrune\.targets|innvt-framework-native-source-pins\.sha256)(?:/|$)")),
    ("private_server_or_shared_services", re.compile(r"(?i)(?:^Servers?(?:/|$)|(?:^|/)Repositories/Servers?(?:/|$)|(?:^|/)(?:SharedServices|(?:Godha|Folium|Tapal|Kanakkupilla|Aquavelle|Rashtreeya|Palma|Brahmand)\.Server|Innvt\.?One|dys_apiGateway|tpt_microService)(?:/|\.|$))")),
    ("private_omega_ava_partner", re.compile(r"(?i)(?:^|/)(?:ava-core|crates/ava-|omega-sysd|omega-core|puliyanmakkal)(?:[/.]|$)")),
    ("private_binary_or_weights", re.compile(r"(?i)(?:(?:libava|ava_mobile_ffi|AvaMobileFfi|Innvt\.Framework\.).*\.(?:dylib|so|a|dll|nupkg|xcframework|framework)$|\.(?:gguf|safetensors|onnx|mlx)$)")),
    ("private_ops_or_requirements", re.compile(r"(?i)(?:^(?:Deployment|Requirements|Memory)(?:/|$)|(?:^|/)Management/Memory(?:/|$))")),
]

# High-confidence secret content patterns (checked on added diff lines)
SECRET_CONTENT_PATTERNS = [
    ("github_pat", re.compile(r"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{30,})\b")),
    ("digitalocean_token", re.compile(r"\bdop_v1_[A-Za-z0-9]{30,}\b")),
    ("private_key_header", re.compile(r"-----BEGIN (?:RSA |EC |OPENSSH |DSA |PGP )?PRIVATE KEY-----")),
    ("aws_access_key", re.compile(r"\bAKIA[0-9A-Z]{16}\b")),
    ("gcp_service_account", re.compile(r'"private_key_id"\s*:\s*"[0-9a-fA-F]{16,}"')),
    ("google_api_key", re.compile(r"\bAIza[0-9A-Za-z_-]{35}\b")),
    ("llm_api_key", re.compile(r"\b(?:sk-ant-[A-Za-z0-9_-]{20,}|sk-proj-[A-Za-z0-9_-]{20,})\b")),
]

max_blob_bytes = 25 * 1024 * 1024 if scan_mode == "oss" else 100 * 1024 * 1024
path_rules = UNIVERSAL_PATH_RULES + (OSS_ONLY_PATH_RULES if scan_mode == "oss" else [])

def git_out(*args):
    return subprocess.check_output(["git", "--no-optional-locks", *args], text=True, errors="replace")

violations = []

for entry in updates:
    local_ref, local_sha, remote_ref, remote_sha = entry.split(" ", 3)
    if local_sha == zero_sha:
        continue  # Branch deletion

    if remote_sha == zero_sha:
        # New branch/tag: inspect entire tree at local_sha + all reachable commits not on any remote
        paths = [p for p in git_out("ls-tree", "-r", "--name-only", local_sha).splitlines() if p]
        rev_range = local_sha
        diff_cmd = ["log", "-p", "--no-color", local_sha, "--not", "--remotes"]
    else:
        rev_range = f"{remote_sha}..{local_sha}"
        paths = sorted(set(
            p for p in git_out("log", "--pretty=format:", "--name-only", "--diff-filter=AMCR", rev_range).splitlines()
            if p
        ))
        diff_cmd = ["diff", "--no-color", "--unified=0", rev_range]

    # 3a. Path boundary check
    for p in paths:
        for rule_name, pat in path_rules:
            if pat.search(p):
                violations.append(f"[{scan_mode.upper()} PATH/{rule_name}] {p}")

    # 3b. Oversized blob check at local_sha
    tree_entries = git_out("ls-tree", "-r", "-l", local_sha).splitlines()
    for line in tree_entries:
        parts = line.split(None, 4)
        if len(parts) == 5 and parts[3].isdigit():
            size = int(parts[3])
            path = parts[4]
            if size > max_blob_bytes:
                mb = size / (1024 * 1024)
                violations.append(f"[{scan_mode.upper()} OVERSIZED>{max_blob_bytes // (1024*1024)}MB] {path} ({mb:.1f} MB)")

    # 3c. Secret content scan on added lines
    diff_text = git_out(*diff_cmd)
    cur_file = "<unknown>"
    for line in diff_text.splitlines():
        if line.startswith("+++ b/"):
            cur_file = line[6:]
            continue
        if not line.startswith("+") or line.startswith("+++"):
            continue
        added = line[1:]
        for sec_name, pat in SECRET_CONTENT_PATTERNS:
            if pat.search(added):
                violations.append(f"[SECRET/{sec_name}] matched added line in {cur_file}")

if violations:
    print(f"[ZERO-LEAK BLOCK] Push aborted ({len(violations)} violation(s) in {scan_mode.upper()} mode):", file=sys.stderr)
    for v in violations[:40]:
        print(f"  - {v}", file=sys.stderr)
    if len(violations) > 40:
        print(f"  ... and {len(violations) - 40} more violation(s).", file=sys.stderr)
    print("Fix or scrub commits before pushing. NEVER use --no-verify.", file=sys.stderr)
    sys.exit(1)
PY

# 4. Optional local gitleaks defense-in-depth scan if installed
if command -v gitleaks >/dev/null 2>&1; then
  if ! gitleaks git --redact --no-banner . >/dev/null 2>&1; then
    echo "[ZERO-LEAK BLOCK] Local gitleaks scan failed. Run 'gitleaks git --redact --verbose .' to inspect." >&2
    exit 1
  fi
fi

exit 0
