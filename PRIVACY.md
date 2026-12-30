# Privacy Policy (Tapal v1 Template — Legal Entity & Counsel Sign-Off Pending)

> **Pre-Release & Legal Gate Notice:** This document reflects Tapal's implemented local-first privacy architecture and Phase 20 design policies (Decisions D1, D2, D6). Final legal entity name, registered corporate address, data protection contact email, jurisdictional notices, and formal legal counsel sign-off are required before general retail App Store, Google Play, or Microsoft Store launch.

## 1. Local-First Data Storage & Direct Provider Connections

- Tapal processes mail, calendars, contacts, tasks, journal entries, rules, and attachments locally on your device inside encrypted SQLCipher storage (`SQLCipher` AES-256) with keys protected by your operating system keystore (`Keychain`, `DPAPI`/`CNG`, `Android Keystore`, `libsecret`).
- Tapal connects directly from your device to the email, calendar, and contact providers you explicitly configure (IMAP/SMTP, Gmail API, Microsoft Graph, CalDAV/CardDAV). Normal reading, composing, searching, and organizing require no Innvt or Tapal cloud account.

## 2. Optional External Routes Disabled by Default

All optional external network routes are disabled by default with zero vendor lock-in:

- Link safety/reputation checks, external contact enrichment, large-file cloud handoffs, external app/MCP connectors, and optional remote AI require explicit user opt-in per action or capability.
- Local MCP Helpers preview exact tool arguments and require scoped user confirmation and per-session tokens.

## 3. Optional Text-Only v1 AI

- Optional AI assistance is **off by default** in Tapal v1 and limited to text-only translation, proofreading, and rewriting (`Global` and `Indic` language tracks).
- Processing uses a supported local on-device engine (`Ava Core` via Framework) or an explicitly consented private gateway; attachments and raw encrypted MIME payloads are excluded unless explicitly permitted by the user.

## 4. Safe Drafts, Unconfirmed Outcomes, Stop Receipts & Local Transfer

- **Unfinished Drafts:** Active unsaved drafts trigger an explicit close confirmation before discarding text and never rewrite previously saved baselines silently.
- **Stop Receipts:** Cooperative Cancellation/Stop operations persist privacy-safe local Stop receipts on device for 90 days (no mail body content stored in receipts).
- **Local Transfer:** Profile migration uses encrypted local bundles and optional QR direct device-to-device end-to-end transfer with zero Tapal relay servers, falling back to OS Share sheets when direct file save is unavailable.

## 5. Cryptographic Mail & v2 Scope Disclosures

- **S/MIME & OpenPGP (v1):** Tapal v1 preserves signed/encrypted MIME bytes untouched, surfaces explicit unsupported warnings without silent plaintext downgrade, and directs users to their provider/system client fallback.
- **v2 Roadmap Features:** Live Matrix Chat, WebRTC/TURN/SFU Calls, and spatial/wearable hosts (Foldables, watchOS, Wear OS, visionOS, Android XR) are deferred to the Tapal v2 Roadmap and are inactive in Tapal v1 binaries.

## 6. Store & Legal Entity Sign-Off Placeholders (Required Before Store Launch)

- `[LEGAL ENTITY NAME]`: Pending final incorporation / publisher confirmation (`Tapal Foundation contributors` pre-release attribution active).
- `[REGISTERED ADDRESS & DPO / PRIVACY CONTACT]`: Pending verified monitored security/privacy contact route prior to Store submission.
