# Release defect review, 19 December 2026

This is a source review and integration test map. It supplements the
[18 December triage](issue-review.md). The twelve-hour results for `04d0f3fb`
predate these changes. Each test class below is part of the active
[application integration suite](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface).

## Which component owns each decision?

| Reports | Design gap and repair | Integration evidence |
| --- | --- | --- |
| #80, #81 | A structural instruction cleared an event needed by the next business step. Publication and resource admission now preserve the pending resume. Business entry or a consuming transition owns consumption. | `PaymentDeliveryTests` covers immediate and queued grants, causation, restart, redelivery and resource cleanup. |
| #82 | A schema set loses type roles. Both registries now check the exact handle type and root state on registration and lookup. References retain the state type internally. Existing persisted fingerprints are unchanged. | `DefinitionContractTests` swaps input and state roles independently on both engines and exercises the original handle. |
| #83 | Schema collection had separate traversals for fixed branches and dynamic items. The compiler now walks both recursively using the same nested instructions as lowering. | `ItemPublicationTests` checks dispatch from plain, conditional and leased bodies and the location of a rejected serializer. |
| #84 | A per-instance stream version cannot serialize a subscription shared across instances. Capture the route revision before checking the projection. The append compares both revisions. A racing writer forces a reload. | `WaitOwnershipTests` races eight invoices on both stores. `DurableResumeMetadataTests` deterministically inserts a competitor after an empty ownership read. |
| #85 | A committed start outlived a thrown registration error. Commit the failure at the observed position before returning ambiguity. A stale observation must reload. A rejected sibling set cannot leave one branch parked. | `WaitOwnershipTests` delivers a second payment before key replay, then checks the failed owner and pending inbox. |
| #86 | PostgreSQL B-tree keys included arbitrary text and expanded routes. Migration 002 retains the text, uses hash exclusion constraints with full equality, and references the numeric root acceptance sequence from fanout targets. | `PostgreSqlOwnershipTests` uses high-entropy keys sharing long prefixes. Provider certification also upgrades an existing 001 target and checks its route revision. |
| #87 | A process-local initialization gate cannot serialize DDL from other workers. Every schema owner takes the same transaction-scoped PostgreSQL lock. The journal and migration changes publish together. | `PostgreSqlOwnershipTests` boots three workers twice. Native initialization tests require both blocked workers to become ready and reject journal drift. |
| #89 | Waiting for a start-key lock could invalidate the earlier event lookup. Recheck the event under that lock before classifying the binding. | `PostgreSqlOwnershipTests` races eight pairs, replays both envelopes and exercises an incompatible start with a distinct event. |
| #91 | A human-readable summary cannot represent ordered causes, item indices or arbitrary code punctuation. Read the matching version of the failed root checkpoint through the existing failure mapper. Retain summary fallback for older or pre-checkpoint failures. | `FailureBoundaryTests` verifies snapshot, output query and output exception before and after reopening. |
| #92, #95, #111 | Root and item execution disagreed on business exceptions and cancellation. Classify at the author call, preserve domain codes, and keep engine cancellation separate. Replace invalid diagnostic characters before durable failure serialization. | `FailureBoundaryTests` covers returned and thrown errors, unexpected I/O, locally cancelled operations, NUL and malformed UTF-16. |
| #101, #102 | Rollover preserved the deadline field while replay deleted its timer. Timer state now distinguishes instance and generation lifetime. A matched root resume is consumed atomically with replacement. Live descendants and leases still prevent rollover. | `GenerationBoundaryTests` checks idle expiry after replacement, repeated direct approval, and delayed rollover. |
| #120 | Snapshot membership and active subscription ownership are separate. An already targeted copy is consumed in the registration append without parking. EV-011 still prohibits two parked owners of the same key. | `WaitOwnershipTests` inserts a newer exclusive subscriber before two earlier recipients reach the wait, then checks replay and a separate correlation delivery. |

## Compatibility and release checks

- The #82 guard prevents local reuse of incompatible type roles. A changed
  deployment must still increment the definition version. The older persisted
  schema set cannot attest which CLR type occupied every role.
- The PostgreSQL migration requires coordinated worker replacement. Older
  fanout writers omit the new root sequence. Follow the
  [upgrade procedure](../../../developers/durable.md#upgrade-a-postgresql-worker-fleet).
- Keep the original sources, failed trials and checksums. Qualify a single
  combined archive after the remaining fixes. Throughput, p95 and restore
  duration are advisory for 1.0. Restore, drain and correctness remain required.
