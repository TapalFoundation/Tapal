# Tapal MCP Auto Connect

Tapal starts its local MCP services from the app and can generate a local Tapal
stdio server entry for known agent hosts. **Automatic publication is held:**
Preview Changes returns no approval ticket, and Configure Apps cannot write host
files. External-file identity, metadata-preserving conditional publication,
durable multi-file recovery, and host execution acceptance remain open.
Helpers has a source-level manual-entry path for supported hosts; desktop and
native acceptance still require final verification. Keep actions local and
policy-controlled inside Tapal.

## Config Targets And Current Publication Boundary

| Target | Candidate path | Format | Current source status |
| --- | --- | --- | --- |
| Codex Desktop | `~/.codex/config.toml` | TOML `[mcp_servers.tapal]` | Automatic held; manual source route, host acceptance pending |
| Codex Terminal | `~/.codex/config.toml` | TOML `[mcp_servers.tapal]` | Automatic held; manual source route, host acceptance pending |
| Claude Code Desktop | `~/.claude.json` | JSON `mcpServers.tapal` | Automatic held; manual source route, host acceptance pending |
| Claude Code Terminal | `~/.claude.json` | JSON `mcpServers.tapal` | Automatic held; manual source route, host acceptance pending |
| Claude Desktop | `~/Library/Application Support/Claude/claude_desktop_config.json` | JSON `mcpServers.tapal` | macOS candidate; automatic held, manual source route, host acceptance pending |
| Antigravity 2.0 | `~/.gemini/antigravity/mcp_config.json` | JSON `mcpServers.tapal` | Automatic and manual held: raw path/custom-entry editor unverified |
| Antigravity CLI | `~/.gemini/antigravity-cli/plugins/tapal-mcp/mcp_config.json` | Plugin MCP config | Automatic and manual held: two-file plugin recovery/host acceptance pending |
| LM Studio | `~/.lmstudio/mcp.json` | JSON `mcpServers.tapal` | Automatic held; candidate path only, prefer in-app MCP editor; host acceptance pending |
| Ollama Desktop | none | none | Bridge required |
| Ollama CLI | none | none | Bridge required |

Ollama is intentionally listed as bridge-required because current Ollama docs
describe using Ollama from MCP clients and exposing Ollama capabilities through
MCP servers, but not a native Ollama Desktop or `ollama` CLI MCP host config file.

The dormant Windows publisher source prepares a protected owner-only ACL on a
fresh same-directory temporary file, but the current admission policy returns
Held before any target file is read or written.
Claude Desktop's macOS
path is listed only on macOS; it is absent from Linux and Windows target lists.
Mobile hosts expose no desktop helper-app config targets. Other candidate
paths and host behavior have not been certified on Linux.

## Manual Setup From Helpers

1. Open **Settings > Helpers**. Enter a helper app name, choose the least-privileged
   access policy needed, and select **Create Access Pass**. Tapal shows the new
   pass once; a previously cleared pass cannot be recovered from the stored
   client record. Select the newly created helper and the intended host.
2. Read the selected host's candidate path and guidance. Select **Show Manual
   Entry** only when ready to copy. Tapal revalidates the current pass before
   showing the credential-bearing entry. **Preview Changes** currently reports
   a held automatic-setup status, issues no approval ticket, and never supplies
   a pasteable working config.
3. Select and copy the read-only manual entry yourself. Copying places the pass
   on the operating-system clipboard; clipboard history and other apps may
   retain it. Do not paste the entry into chat, logs, tickets, or shared files.
   Back up the existing host config privately and preserve its permissions.
4. Merge the Tapal entry into the existing host config as described below. Do
   not replace unrelated host settings or other MCP servers. Tapal does not
   write, parse, validate, or certify your manual edit. Restart or reload the
   host and check its MCP server list. In Tapal, **Hide Manual Entry** and
   **Clear Access Pass** after pasting. Clear the OS clipboard using its own
   controls; hiding or clearing in Tapal cannot erase clipboard history.

| Host | Manual destination and merge | Reload/check |
| --- | --- | --- |
| Codex Desktop and Codex Terminal | Shared `~/.codex/config.toml`. Insert the entire generated `# Tapal MCP begin` through `# Tapal MCP end` TOML block once; keep other TOML sections and existing `mcp_servers` entries. If a Tapal block already exists, resolve it deliberately instead of appending a duplicate. | Restart Desktop or the terminal session; inspect `/mcp` where available. |
| Claude Code Desktop and Claude Code Terminal | Shared user config candidate `~/.claude.json`. In the existing JSON root, merge only the generated `mcpServers.tapal` object into `mcpServers`. Preserve every other root property and server. | Restart Claude Code or use `/mcp`. Verify the user-scope server is recognized. |
| Claude Desktop (macOS only) | `~/Library/Application Support/Claude/claude_desktop_config.json`. Merge only generated `mcpServers.tapal` into the existing root `mcpServers` object. | Quit and reopen Claude Desktop; inspect its MCP/server diagnostics. |
| Antigravity 2.0 | **Held.** Tapal's `~/.gemini/antigravity/mcp_config.json` is an unverified candidate path. Current host documentation points to **Settings > Customizations > Installed MCP Servers**, but does not establish a custom-entry editor or prove that candidate file is loaded. Tapal does not expose a manual entry for this target yet. | Wait for verified custom-entry/path steps and host acceptance. |
| LM Studio | Prefer **Program > Install > Edit mcp.json** in the app. Tapal's `~/.lmstudio/mcp.json` is a candidate that may vary by version/platform. Merge only `mcpServers.tapal` into the existing `mcpServers` object, preserving other servers. | Enable mcp.json servers in LM Studio if required, then reload its Program/MCP list. |
| Antigravity CLI | **Held.** The plugin target needs both `plugin.json` and `mcp_config.json`, official host guidance describes `agy plugin install` rather than unverified direct staged placement, and current host documentation also describes a separate global `~/.gemini/config/mcp_config.json` route. Tapal does not expose a lone CLI manual entry as a complete setup and preserves external-file custody gates. | Wait for verified `agy plugin install` two-file lifecycle steps and deferred host acceptance. |
| Ollama Desktop and Ollama CLI | No direct MCP host config target in Tapal. A separately verified MCP host/bridge is required. | Verify through that host or bridge. |

For JSON hosts, the generated text is a small JSON object with a
`mcpServers.tapal` member. It is **not** a replacement for an existing host
file. If the existing file is malformed or its shape is unfamiliar, stop and
repair/verify it in the host's own tooling before adding Tapal. The generated
entry contains `TAPAL_MCP_TOKEN`; do not use a redacted preview as its value.

## Registry limits and refusal

The local registry source accepts at most 256 retained helper records. Revoked
records remain retained and count toward that limit. Names are limited to 256
UTF-16 units before trimming; stored client IDs are limited to 128 units. A
registry document must fit both 1 MiB of UTF-8 and 1,048,576 UTF-16 units, with
only the supported fields and at most the nine current unique permissions.

Tokens longer than 256 UTF-16 units are refused before hashing. Current
Tapal-issued passes have 49 ASCII characters and fit that limit. A manually
seeded older hash may represent a longer token: its record remains stored,
but that token is no longer admitted.

An oversized or unsupported registry is held; a full registry refuses new
registrations. Admission refusal does not delete records, trim the stored
document, reset passes or automatically migrate data.
Preserve the private data for a separately reviewed recovery or migration.
Revoking a helper does not free a retained slot. A platform may impose a smaller
storage limit, so these numbers do not promise that every platform can store
256 clients or a maximum-size document.

These are local codec/API source limits. Bounds before native/decrypted reads,
complete UI/native snapshots, and final desktop/iOS/Android verification remain
separate acceptance work. Existing manual setup and automatic-publication holds
above still apply.

## Source Basis

- OpenAI Codex config reference documents user-level config at
  `~/.codex/config.toml` and `mcp_servers.<id>` keys for MCP stdio and HTTP
  servers: <https://developers.openai.com/codex/config-reference>
- Anthropic Claude Code documents MCP commands, user/project scopes, `/mcp`, and
  `.mcp.json`/`mcpServers` structure: <https://docs.anthropic.com/en/docs/claude-code/mcp>
- MCP's Claude Desktop quickstart documents `claude_desktop_config.json` with
  `mcpServers`: <https://modelcontextprotocol.io/quickstart/user>
- Google Antigravity documents its MCP settings surface, while the candidate
  raw path above is not established by that page: <https://www.antigravity.google/docs/mcp>
- Google Antigravity CLI documents both a global MCP config and plugin folders;
  plugin manifests use a separate `plugin.json`:
  <https://www.antigravity.google/docs/cli/features>,
  <https://www.antigravity.google/docs/plugins?tab=cli>
- LM Studio documents its **Program > Install > Edit mcp.json** route and MCP
  server enablement: <https://beta.lmstudio.ai/docs/app/mcp>,
  <https://lmstudio.ai/docs/developer/core/mcp>
- Ollama documents MCP usage through MCP clients and bridge servers, not a native
  Ollama host config file: <https://docs.ollama.com/capabilities/web-search>

## Behavior

The generator can produce a `tapal` server entry for a deliberate manual copy.
For Codex, the generated TOML block is wrapped in `# Tapal MCP begin` and
`# Tapal MCP end`. For JSON hosts, the generated object contains
`mcpServers.tapal`. The dormant automatic planner can reject incompatible
config shapes and preserve unrelated host config, but the current admission
policy returns Held **before** it builds a plan or reads a target file. No
approval ticket is issued. A generated entry does not prove that the host
accepts or launches it.

The stdio server receives a per-client token through `TAPAL_MCP_TOKEN`; tool
permissions remain enforced by Tapal's in-app agent policy and audit log.
The installer still lacks a durable multi-file rollback journal and a
compare-and-rename transaction against noncooperating external writers. These
limits and final host-specific execution must be resolved before claiming
automatic setup as certified.
