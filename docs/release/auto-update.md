# Tapal Auto-Update Strategy

Tapal uses three release channels:

- Alpha: manual updates are acceptable; unsigned local artifacts can be used for
  developer and trusted tester validation.
- Beta: signed artifacts are required; updates can be promoted only after
  provider, import, MCP, and migration smoke coverage.
- Stable: signed artifacts are required; updates can be promoted only from beta
  after security review, accessibility review, performance budget review, and
  migration sign-off.

The update feed must never carry mailbox content, account identifiers, tokens, or
crash payloads. It should include only version, channel, platform, artifact URL,
signature/hash, release notes, and minimum supported version.

The current repository does not ship an updater implementation yet. Phase 10
establishes the channel policy and signing gates so the updater can be added
without weakening platform security.
