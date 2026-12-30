## Summary

-

## Change Type

- [ ] Bug fix
- [ ] Feature
- [ ] Provider integration
- [ ] MCP/policy change
- [ ] Storage migration
- [ ] Documentation or release/process change

## Privacy And Safety

- [ ] No real mailbox content, addresses, tokens, app passwords, OAuth secrets, raw MIME, or local user paths are included.
- [ ] MCP permissions, destructive actions, send/draft behavior, and audit impact were considered.
- [ ] Provider credential or token handling was reviewed, if touched.
- [ ] Crash diagnostics, logs, imports, attachments, HTML/MIME, or calendar invite handling were reviewed, if touched.

## Verification

Commands run:

```bash

```

- [ ] Added or updated tests for behavior changes.
- [ ] Updated docs for user-visible setup, provider, MCP, security, packaging, or contributor workflow changes.
- [ ] Ran `bash scripts/check-format.sh`.
- [ ] Ran relevant `dotnet test` command(s).
- [ ] Ran `bash scripts/release-readiness.sh` or explained why it was not run.
- [ ] For public-source changes, used a fresh empty private export parent as shown in `CONTRIBUTING.md`, then ran the public-tree and sensitive-content checkers on that export. Preserved the parent for read-only inspection; public-export CI is a separate gate.
- [ ] Every commit includes a Developer Certificate of Origin sign-off (`git commit -s`).

## Notes For Reviewers

-
