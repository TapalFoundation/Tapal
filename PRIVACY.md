# Privacy

Tapal's public App is designed to process mail, contacts, calendars, tasks,
search indexes, and local intelligence on the user's device. The App repository
does not include a Tapal-hosted mail relay or telemetry service.

Provider connections are made directly from the application to the configured
provider. Local-agent access is authenticated, scoped, rate-limited, and
audited. AI features are local-only in the current public implementation and
normal mail workflows must remain usable with AI disabled.

Diagnostics and support exports are user-initiated and must be sanitized before
sharing. Users and contributors must never publish real mailbox content,
addresses, credentials, raw MIME, local paths, or private diagnostics in issues
or test fixtures.

This engineering privacy statement is not a final hosted-service privacy
notice. Any future optional service must publish separate terms, regional
notices, retention rules, subprocessors, and consent controls before accepting
user data.
