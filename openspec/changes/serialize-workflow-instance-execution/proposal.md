## Why

PR [#74](https://github.com/dekrevedko/Workflow-orca/pull/74) coordinates individual steps, commands and recovery signals at different points. One execution owner per active workflow instance would prevent competing advancement from invalidating a healthy result while keeping cancellation and deadlines responsive.

## What Changes

- Give both engines a shared, non-reentrant scheduling rule. Starts, continuations, waits, timers, retries and management requests use one logical owner per instance. Run author code on detached state and serialize its outcome.
- **BREAKING** Replace the durable host's conflict-only distribution contract with renewable, fenced execution grants. Require fresh, versioned provider storage and a coordinated writer cutover. Preserve expected-version appends as a separate check.
- Make cancellation, termination, deadline election, physical return and resource disposition distinct decisions. Reuse existing operation identities and deadlines during recovery. Never infer that an external operation stopped from the loss of an execution grant.
- Verify the same schedules on both engines and stale-worker races on real PostgreSQL and SQL Server stores. Retain InMemory for development and existing provider support tiers.

## Capabilities

### New Capabilities

None. The change strengthens existing runtime and provider guarantees.

### Modified Capabilities

- `state-driven-runtime`: shares instance ownership, admission and scheduling across modes.
- `durable-runtime`: fences advancement across workers, preserves recovery signals and distinguishes fresh retries from redispatch.
- `durable-persistence-and-outbox`: serializes grants, conditional writes, handoff and claim disposition.
- `management-and-querying`: orders stop decisions and observes logical outcomes separately from physical settlement.
- `quality-and-verification`: requires adversarial schedules, process recovery, parity and performance evidence.

## Impact

Baseline [4224315b418024253e157b9f6c83c9b3030cf331](https://github.com/dekrevedko/Workflow-orca/commit/4224315b418024253e157b9f6c83c9b3030cf331) on `codex/stable-release-readiness`. This is a separate proposal. It affects OrcaCore.Core, both engine implementations, durable hosting, internal provider contracts, all three stores, verification and operations guidance. It requires amendments to CR-018/019/030/031/040–044, DU-022/053–056/060 and DR-013/030/034–036/038 and their related requirements before source work.

Keep application signatures, deployment tiers and cooperative fiber semantics. Preserve advanced port signatures for compatibility, but block legacy unfenced claim operations on new stores. Package consumers using those operations must switch to fenced hosting before cutover. No Orleans package, cluster dependency, new public configuration, distributed ephemeral registry, migration of live stores, general cross-stream atomicity or exactly-once external effects. No product implementation or release approval is included.
