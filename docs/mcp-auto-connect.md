# Tapal MCP Auto Connect

Tapal starts its local MCP services from the app and can install the local Tapal
stdio server entry into known agent hosts. The goal is zero hand-written config
for users while keeping every action local and policy-controlled inside Tapal.

## Supported Automatic Targets

| Target | Install path | Format | Status |
| --- | --- | --- | --- |
| Codex Desktop | `~/.codex/config.toml` | TOML `[mcp_servers.tapal]` | Automatic |
| Codex Terminal | `~/.codex/config.toml` | TOML `[mcp_servers.tapal]` | Automatic |
| Claude Code Desktop | `~/.claude.json` | JSON `mcpServers.tapal` | Automatic |
| Claude Code Terminal | `~/.claude.json` | JSON `mcpServers.tapal` | Automatic |
| Claude Desktop | `~/Library/Application Support/Claude/claude_desktop_config.json` | JSON `mcpServers.tapal` | Automatic |
| Antigravity 2.0 | `~/.gemini/antigravity/mcp_config.json` | JSON `mcpServers.tapal` | Automatic |
| Antigravity CLI | `~/.gemini/antigravity-cli/plugins/tapal-mcp/mcp_config.json` | Plugin MCP config | Automatic |
| LM Studio | `~/.lmstudio/mcp.json` | JSON `mcpServers.tapal` | Automatic |
| Ollama Desktop | none | none | Bridge required |
| Ollama CLI | none | none | Bridge required |

Ollama is intentionally listed as bridge-required because current Ollama docs
describe using Ollama from MCP clients and exposing Ollama capabilities through
MCP servers, but not a native Ollama Desktop or `ollama` CLI MCP host config file.

## Source Basis

- OpenAI Codex config reference documents user-level config at
  `~/.codex/config.toml` and `mcp_servers.<id>` keys for MCP stdio and HTTP
  servers: <https://developers.openai.com/codex/config-reference>
- Anthropic Claude Code documents MCP commands, user/project scopes, `/mcp`, and
  `.mcp.json`/`mcpServers` structure: <https://docs.anthropic.com/en/docs/claude-code/mcp>
- MCP's Claude Desktop quickstart documents `claude_desktop_config.json` with
  `mcpServers`: <https://modelcontextprotocol.io/quickstart/user>
- Google Antigravity documents raw MCP config at
  `~/.gemini/antigravity/mcp_config.json`: <https://antigravity.google/docs/mcp>
- Google Antigravity CLI documents plugins under
  `~/.gemini/antigravity-cli/plugins/<plugin_name>/` with optional
  `mcp_config.json`: <https://antigravity.google/docs/cli-features>
- LM Studio documents MCP host support through `mcp.json`:
  <https://lmstudio.ai/docs/app/plugins/mcp>
- Ollama documents MCP usage through MCP clients and bridge servers, not a native
  Ollama host config file: <https://docs.ollama.com/capabilities/web-search>

## Behavior

Tapal writes only a `tapal` server entry and preserves existing host config. For
Codex, the generated TOML block is wrapped in `# Tapal MCP begin` and
`# Tapal MCP end` so it can be updated safely. For JSON-based hosts, Tapal
upserts `mcpServers.tapal`.

The stdio server receives a per-client token through `TAPAL_MCP_TOKEN`; tool
permissions remain enforced by Tapal's in-app agent policy and audit log.
