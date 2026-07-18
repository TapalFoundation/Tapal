# Legacy Tapal MCP Migration

The former TypeScript `apple-mail-mcp` repository is archived separately as
reference material. It is not part of this public App repository and is no
longer the strategic runtime.

## Compatibility Goal

The first C# MCP server keeps the useful legacy mail tool names and JSON shapes
where practical. Legacy tools such as `mail_accounts`, `mail_list`, `mail_read`,
`mail_search`, `mail_compose`, `mail_reply`, `mail_forward`, `mail_flag`,
`mail_mark_read`, `mail_move`, `mail_batch`, `mail_trash`, and
`mail_bulk_delete` map to Tapal app services and the local store.

## Policy Change

The legacy `ALLOW_SEND` environment switch is replaced by per-client in-app
policy:

- read-only
- draft-only
- send with confirmation
- send allowed
- destructive actions with confirmation

Every agent call is audited, and loopback HTTP must bind only to local
interfaces.

## Migration Steps

1. Install and launch the Tapal desktop app.
2. Create or import at least one account.
3. Open the MCP panel and create an agent client.
4. Generate a config snippet for Codex, Claude Code, Claude Desktop, Cursor,
   Windsurf, or Zed.
5. Remove old `apple-mail-mcp` launcher references after the new config works.

## Acceptance

An existing user can move from the TypeScript Apple Mail MCP server to the Tapal
desktop app without losing the local-agent workflow, while gaining scoped tokens,
audit logs, and policy-controlled send/destructive behavior.
