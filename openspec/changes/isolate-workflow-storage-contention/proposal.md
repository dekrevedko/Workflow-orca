## Why

SQL Server can time out admitting unrelated Durable workflows before the first continuation claim. One schema-wide workflow document ties an instance's write cost and progress to every other instance in that schema. The [investigation](artifacts/measurements.md) separates this from ownership correctness and scheduling policy.

## What Changes

- Define the smallest set of records each operation must protect. Preserve the existing atomic business decisions, per-instance execution authority, start idempotency, fair delivery, protected recovery and DAG replay.
- Route read-only SQL Server pool inspections through a read path and test revision stability independently of storage conversion. Read PostgreSQL pool snapshots from one consistent view and detach in-memory waiter values. Protect wait binding per exact key on both servers.
- **BREAKING** for the SQL Server storage format. Replace the experimental SQL Server workflow document with keyed records and indexed work discovery. Require a separately verified offline conversion for populated stores. Keep an isolated predecessor and forbid mixed writers.
- Test independence of disjoint work and contention on shared keys separately. Keep PostgreSQL as the relational reference and InMemory as the development semantics reference. Apply bounded per-record work to a future SQLite provider within its proposed single-owner deployment.
- Retain public ports, grouping limits, claim lifetimes and support tiers. No SQLite implementation, new broker, automatic sharding, or application-wide tuning changes are included.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `durable-persistence-and-outbox`: Requirements for record scope, atomic indexed selection, and lossless storage replacement.
- `quality-and-verification`: A contention and conversion evidence matrix per deployment model.

## Impact

The proposed target spans SQL Server persistence, schema versioning, operator cutover and provider certification. PostgreSQL and InMemory need the scoped pool and catalog changes above and comparison tests. SQLite remains a [separate proposal](../add-sqlite-durable-provider/proposal.md). A physical SQL Server format change requires a coordinated upgrade. Existing data must remain recoverable.

This is a review draft based on `045b4caa`. [Design](design.md) · [Contract mapping](artifacts/contracts.md) · [Implementation sequence](tasks.md). The current checkout contains only the proposal and disposable evidence. Canonical requirements, product code, migrations and support tiers are unchanged.
