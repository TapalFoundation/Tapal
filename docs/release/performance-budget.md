# Tapal Performance Budget

Tapal is a desktop mail client. Release readiness is measured against local
mailbox behavior, not marketing-page metrics.

| Metric | Target | Measurement |
| --- | --- | --- |
| Cold launch | <= 2500 ms | Process start to first interactive window. |
| Mailbox switch | <= 250 ms | Render a different folder from local cache with a 50k-message fixture. |
| Search latency | <= 150 ms | Return first page of SQLite FTS results over subject, sender, recipients, body preview, and attachment names. |
| Sync throughput | >= 1000 headers/min | Provider contract gateway replay without artificial network sleeps. |
| Memory ceiling | <= 512 MB | After mailbox load, search, and one queued-operation replay pass on a 50k-message fixture. |

Existing tests prove 50k-message ingestion and search shape. The next production
scale gate is:

```bash
bash scripts/run-production-scale-tests.sh
```

That opt-in gate sets `TAPAL_RUN_PRODUCTION_SCALE_TESTS=1` and runs the
production-scale integration category. The current production-scale fixture
ingests 250k messages across 10 folders, attaches an 8 MB blob, verifies a 5k
message long thread, and searches both message text and attachment names.

The next production step is to collect these timing measurements in CI and fail
builds when the budgets regress.
