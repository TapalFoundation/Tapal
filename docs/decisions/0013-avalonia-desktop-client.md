# 0013 — Avalonia/.NET Desktop Client Supersedes Tauri Native Client

**Status:** Superseded by `0014-cross-platform-app-hosts.md`

**Supersedes:** `apple-mail-mcp/docs/decisions/0009-tauri-for-native-client.md`

## Decision

Tapal's native-client runtime is now a pure C#/.NET desktop application built
with Avalonia. The TypeScript Apple Mail MCP server remains legacy reference
material; it is not embedded as the new backend runtime.

The initial implementation targets .NET 10 and the newest stable Avalonia
11.3.x packages available from NuGet. Avalonia 12 documentation/templates are
tracked separately; the runtime package line will move when NuGet publishes a
compatible stable desktop package set.

## Consequences

- The product center moves to `Tapal.slnx`.
- The UI, sync engine, local store, provider integrations, and MCP server share
  .NET domain services.
- MCP support uses the official C# SDK in the implementation phase.
- macOS, Windows, and Linux are supported from the start of the desktop-client
  architecture.
- The no-Tapal-cloud privacy rule remains unchanged.

## Rationale

Avalonia keeps the cross-platform desktop goal while avoiding a webview/native
split between TypeScript UI code and Rust/Tauri runtime code. Since Tapal is now
a full email client rather than only an MCP translator, keeping mail sync,
storage, policy, and UI behavior in one .NET runtime is the simpler long-term
architecture.
