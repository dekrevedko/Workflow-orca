# Historical SQLite contract drafts

These four files are unchanged proposals from [ee34c278](https://github.com/dekrevedko/Workflow-orca/tree/ee34c2787e8bf25d6e73da9fe699e0123e3d0124/openspec/changes/add-sqlite-durable-provider/specs). They describe an older package and provider baseline. Use them for comparison only. Do not synchronize them into canonical specs.

| Draft | What to review against current master |
| --- | --- |
| [Repository foundation](repository-foundation/spec.md) | Explicit admission of a new package, dependency isolation, native assets and clean consumers |
| [Developer surface](developer-facing-surface/spec.md) | Provider registration, options, role ownership and support labels |
| [Persistence](durable-persistence-and-outbox/spec.md) | Current append, schema, delivery, observer, recovery and fencing semantics |
| [Verification](quality-and-verification/spec.md) | Real-file tests, single-owner equivalents and crash qualification |

Preserve the current twelve-package baseline until a reviewed amendment selects a release. Keep SQL Server experimental. Use the existing shared DAG bridge. See [the implementation tasks](../../tasks.md).
