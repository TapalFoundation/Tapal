# Security Policy (NSA CNSA 2.0 Post-Quantum Standard)

This repository is part of the **Innvt** ecosystem and adheres to a local-first, zero-leak, **NSA CNSA 2.0 Post-Quantum Cryptography (PQC)** security standard.

## Supported Versions

Security fixes are provided for the latest released version on `main`. Older releases and development snapshots may require upgrading before a fix is delivered.

| Version | Supported |
| :--- | :--- |
| Latest release (`main`) | Yes |
| Older releases | Upgrade required |

## Reporting a Vulnerability

**Do NOT open a public GitHub Issue, Pull Request, or Discussion for security vulnerabilities, exploit payloads, leaked credentials, or user data.**

Report vulnerabilities privately through **GitHub Private Vulnerability Reporting** (`Security` → `Advisories` → `Report a vulnerability` in this repository).

Please include:
- A clear description of the vulnerability and affected component/version.
- Minimal reproduction steps or proof-of-concept (without live user data or real credentials).
- Assessed impact and any suggested remediation.

We target acknowledgment within **72 hours** and coordinated disclosure once a verified fix is released.

## Cryptographic & Supply-Chain Standard (NSA CNSA 2.0)

All Innvt products and release artifacts standardize on **NSA CNSA 2.0** (NIST FIPS 203, FIPS 204, FIPS 205, SP 800-208):

| Domain | Standard |
| :--- | :--- |
| **Key Establishment (KEM)** | NIST FIPS 203 **ML-KEM-1024** *(hybrid `X25519MLKEM768` / `SecP384r1MLKEM1024` for TLS 1.3 interop)* |
| **Digital Signatures (Identity / Artifacts)** | NIST FIPS 204 **ML-DSA-87** *(composite `Ed25519 + ML-DSA-87` during external interop transition)* |
| **Long-Lived Software & OS Release Signing** | NIST FIPS 205 **SLH-DSA-SHA2-256s** / SP 800-208 **LMS/XMSS** |
| **Symmetric Encryption** | **AES-256-GCM** / SQLCipher **AES-256** |
| **Cryptographic Hashing & Integrity** | **SHA-384** / **SHA-512** (`SHA3-384+`) |
| **Git / SSH Transport** | OpenSSH PQ hybrid KEX (`mlkem768x25519-sha256` / `sntrup761x25519-sha512@openssh.com`) |

## Verifying Official Releases

Official releases published from this repository provide:
1. **`SHA512SUMS` / `SHA384SUMS`** cryptographic integrity manifests (plus `SHA256SUMS` where required for external tooling compatibility).
2. **SPDX 2.3 SBOM** (`*.spdx.json`) describing all included components and dependency licenses.
3. **GitHub Artifact Attestations** (`gh attestation verify`) and detached CNSA 2.0 post-quantum release signatures (`.sig.mldsa87` / `.sig.slhdsa`) where published.
4. **Signed commits and tags** verified under maintainer keys belonging to the owning foundation.

## Boundary & Privacy Guarantees

- **Local-First Architecture:** Open-source client applications operate locally without requiring a proprietary Innvt server.
- **Zero-Secret Repository Hygiene:** All commits and pull requests are enforced by automated pre-push hooks, GitHub Push Rulesets, and hard-fail CI secret/boundary scanning (`zero-leak-ci.yml`).
- **No Unverified Binaries or Private Keys:** Never trust unofficial mirrors or unsigned builds.
