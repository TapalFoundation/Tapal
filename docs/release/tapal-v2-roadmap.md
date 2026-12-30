# Tapal v1 vs v2 Roadmap Boundary (Decisions D1 & D2)

Status: Active v1 Production Scope Definition (2026-12-28)

This document defines the boundary between **Tapal v1** (currently targeting macOS, Windows, iPhone/iPad, Android phone/tablet, and Website) and the **Tapal v2 Roadmap**, as established under Phase 20 scope decisions D1 and D2.

## Tapal v1 Scope (Active Delivery)

- **Platforms:** macOS, Windows (`Tapal.Platform.Desktop`, with Linux retained as a development target), Website (`TAP-WEB-01..07`), iPhone & iPad (`Tapal.Platform.iOS`), and Android Phone & Tablet (`Tapal.Platform.Android`).
- **Core Productivity & Mail:** Local-first SQLCipher mail/PIM storage, unified & per-account mail views (Classic, Focus, Grouped), safe compose & draft recovery (Q5 close-blocker), Cleaning Assistant, Mail Subscriptions, Rules, Quick Actions, Calendar, Tasks, Journal, Contacts, Files & Attachment Memory, Local Import (`EML`, `MBOX`, `vCard`, Apple Mail, Thunderbird), Encrypted Profile Transfer & QR Direct E2E fallback, Local MCP Helpers, and optional text-only v1 AI (`TapalAiLanguageTrack`: Global & Indic).
- **S/MIME & OpenPGP in v1 (`L1562–L1563`):** Tapal v1 preserves original RFC 5322 cryptographic MIME payloads untouched, displays an explicit unsupported-crypto status indicator without silent plaintext downgrade or unverified trust claims, and directs users to their configured provider or dedicated system S/MIME/PGP client as an explicit provider fallback. See [docs/release/encrypted-mail.md](encrypted-mail.md).

## Tapal v2 Spatial & Wearable Roadmap (Decision D1)

Extended spatial, wrist, and multi-hinge hardware targets are cleanly deferred from v1 release gates into the **v2 Spatial & Wearable Roadmap**:

| Checklist ID | Target Family | v2 Scope |
| --- | --- | --- |
| `TAPAL-FOLDABLE-ANDROID-ADOPTION-1` | Android Foldables | Dual-pane / tabletop posture, hinge gap continuity, outer/inner shell state preservation |
| `TAPAL-FOLDABLE-IOS-ADOPTION-1` | iOS Foldables | Future iOS foldable scene-size-class adaptation once physical target hardware ships |
| `TAPAL-WATCHOS-ADOPTION-1` | Apple Watch / watchOS | Glanceable private agenda, priority triage, and iPhone companion handoff |
| `TAPAL-WEAROS-ADOPTION-1` | Android Wear OS | Watch tile/glance notifications and companion handoff |
| `TAPAL-VISIONOS-ADOPTION-1` | Apple Vision Pro / visionOS | System-adaptive spatial translucency windows (no forced Dark toggle) and spatial multi-panel workspace |
| `TAPAL-ANDROID-XR-ADOPTION-1` | Android XR | XR-differentiated spatial orbiter & panel layouts beyond 2D tablet compatibility |

Editable design concepts for these surfaces remain preserved in the product Figma file under explicit `v2 Roadmap` tags outside screen bounds.

## Tapal v2 Real-Time Communications Roadmap (Decision D2)

Live peer messaging and real-time media calling are deferred from the v1 Mail & PIM release into the **v2 Real-Time Comms Roadmap**:

- **Live Matrix Chat (`TAPAL-CHAT-*`):** End-to-end encrypted Matrix rooms, key backup/cross-signing UX, live room synchronization, and real-time thread composers (`02 · Desktop` & `03 · Mobile & Tablet` Chat/Calls concepts tagged `v2 Roadmap` in Figma).
- **WebRTC / TURN / SFU Calls (`TAPAL-CALL-*`):** Audio/video call invitations, microphone/camera permission & device negotiation, native screen sharing, and TURN/SFU signaling.
- **v1 Client Posture:** Tapal v1 keeps its navigation shell focused on Mail, Calendar, Tasks, Contacts, Journal, Files, Cleaning, Subscriptions, Rules, and Helpers without advertising unavailable real-time Matrix Chat or WebRTC calling endpoints.
