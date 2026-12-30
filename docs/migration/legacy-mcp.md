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

Audit records track agent activity, and loopback HTTP must bind only to local
interfaces. Draft publication results retain their original outcome if subsequent
audit recording fails; those responses include `auditAttention`.

## Draft preparation and publication

Draft mode in `mail_compose`, `mail_reply`, `mail_forward`, and
`mail_calendar_respond` prepares an exact `saveIntent` when source and identity
checks permit it; it does not save a draft. The current intent response is
`draft_prepared_held`: first publication remains unavailable until the original
selected account can be securely bound. Retain that object for review; do not
assume a standalone `mail_draft_publish` call can save a new draft. Existing
historical publication can be reconciled only with its unchanged original intent.
Use `mail_draft_observe` with the original account and operation IDs after an
uncertain result. See [the draft protocol](../mcp-draft-publication.md) for
outcomes, limits and remaining holds. Explicit send mode remains a separate
policy-controlled action and does not lift the draft-publication hold.

## Migration Steps

1. Install and launch the Tapal desktop app.
2. Create or import at least one account.
3. Open the MCP panel and create an agent client.
4. Preview a config entry for a currently listed host: Codex, Claude Code,
   Claude Desktop (macOS), Antigravity, or LM Studio. Follow the host-specific
   availability and certification limits in [MCP Auto Connect](../mcp-auto-connect.md).
5. Remove old `apple-mail-mcp` launcher references after the new config works.

## Acceptance

Migration acceptance requires final host/client validation of scoped tokens,
audit logs and policy-controlled send/destructive behavior. The current held
first-draft-publication route is a workflow limitation, so complete legacy
workflow compatibility is not yet established.
