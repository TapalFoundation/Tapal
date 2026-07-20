# Security Policy

Thank you for helping keep Tapal safe. Tapal handles private mail, contacts,
calendar data, local credentials, and agent-initiated actions, so we treat
security reports with high priority.

## Supported Versions

Tapal is pre-release. While the project is in `0.x`, only the latest published
release receives security fixes.

| Version | Supported |
| --- | --- |
| `0.3.x` | Yes, latest release only |
| Older `0.x` releases | No |

This policy will be updated before a stable `1.0.0` release.

## Reporting a Vulnerability

Please do not open a public issue for security reports.

Preferred channel:

[Report a vulnerability through GitHub Security Advisories](https://github.com/TapalFoundation/Tapal/security/advisories/new)

Email fallback:

`security@cyberionhelix.com`

Use the subject line `[Tapal Security] <short summary>`.

## What to Include

A useful report includes:

- affected Tapal version or commit
- operating system and architecture
- exact reproduction steps, commands, or MCP tool calls
- expected and actual behavior
- impact, including what data or action could be exposed
- proof of concept using sanitized data only
- suggested fix, if you have one

Do not include real mailbox content, private addresses, tokens, app passwords,
OAuth refresh tokens, raw MIME from a real account, or personal filesystem
paths unless we explicitly coordinate a private transfer.

Before public mirroring or release handoff, run `scripts/export-public-tree.sh`
and `scripts/check-sensitive-content.sh` against the exported tree. The scanner
is a conservative guardrail for obvious secrets, not a replacement for manual
review.

## Scope

In scope:

- MCP token, policy, rate-limit, approval, or audit bypasses
- unintended send, draft, delete, archive, move, read-state, calendar, or
  contact mutation
- local loopback server authentication or origin mistakes
- provider credential, OAuth token, or app-password exposure
- path traversal, arbitrary file read/write, unsafe imports, or unsafe package
  artifact handling
- HTML, MIME, attachment, calendar invite, or remote-resource handling that can
  disclose data or execute code
- crash diagnostics, logs, or telemetry surfaces that leak mail content,
  addresses, secrets, local user paths, or raw MIME
- supply-chain vulnerabilities in production dependencies

Usually out of scope:

- issues that require the user to already run arbitrary local code with their
  full permissions
- vulnerabilities in mail providers, operating systems, or LLM products that do
  not involve Tapal behavior
- dependency advisories already fixed in the latest Tapal release
- hallucinated or incorrect agent suggestions where Tapal policy gates still
  prevent unauthorized mutation

## Response Targets

| Step | Target |
| --- | --- |
| Acknowledge report | within 72 hours |
| Triage and confirm or reject | within 7 days |
| Share mitigation or fix plan | within 30 days |
| Coordinate release and disclosure | case by case |

We follow coordinated disclosure and ask reporters not to publish details until
a fixed release is available or until 90 days have passed, whichever comes
first.

## Credit

Security researchers who report valid issues may be credited in the advisory
and release notes if they want credit.
