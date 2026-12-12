# P03 — initialization, migration integrity and readiness

Design checkpoint: `d4aeb23996508d8659ea774ebb8da1e0c52e2ced`.
Provider/hosting runtime source remains the entry `3980eaf7` implementation.
Status: prospective exact-file review. No P03 execution or defect is credited.

## Requirements and scope

Use `durable-persistence-and-outbox`'s greenfield first-create and migration
content-integrity requirements, `durable-runtime`'s staged catalog/binding rules,
and the hosting readiness boundary. A failed initializer must remain visibly
unready and must not execute admitted business work. A complete healthy schema
and a supported fresh retry matter separately from both first calls returning.

Do not demand a new concurrent-start success guarantee. Do not accept arbitrary
database failures as benign losers. PostgreSQL's journal creation, read of
applied IDs and subsequent migration transaction are distinct operations.
SQL Server already owns a transaction-scoped schema migration application lock
before its schema/journal/migration DDL.

## Five new native controller rows

| Row | Controlled cut and observations | Positive outcome |
| --- | --- | --- |
| PG journal creation | Start two independent tagged Generic Hosts against one initially empty provider namespace. A fixture-owned DDL-start trigger blocks their actual initial journal CREATE before execution. Independently observe both requests, distinct PIDs, transaction/virtual-transaction identities, exact command and controller blocker. At the cut the journal/provider objects are absent. | Capture both actual first-call outcomes and failing stage, if any. At least one first initializer completes. Verify the whole schema/journal, dispose/join both roots, then a fresh host reaches readiness and performs a real public write/read. |
| PG unapplied migration | From pristine provider artifacts, let A create the real empty journal and reach the first non-journal migration DDL; now start B. Observe both tagged native migration transactions blocked at that DDL, with committed empty journal and no committed business objects. | Same healthy/schema/cold-retry criteria. This is a second opening, not simultaneous creation of the journal. |
| SQL migration lock | Controller owns the exact `orcacore:migrations:<schema>` application lock in an owned database. Both independent tagged Generic Hosts must reach their real transaction-owned migration-lock requests. Observe native SPIDs, transactions, APPLICATION waits and blocker. Before release the provider schema/journal do not exist. | Release the fixture lock, observe both actual startup outcomes and the provider's complete journal/catalog. Without a separately justified native failure, expect both roots to initialize under the production lock. Fresh cold public write/read afterward. |
| PG altered digest | Seed real eligible durable continuation work without executing its author body, dispose the seeder, then change only the applied `001_initial` digest. Start a fresh actual Generic Host with that definition staged. | Exact changed-content startup error, no ApplicationStarted, zero author effects, unchanged pending record/attempt, W/facts/checkpoint and bad journal. Restore exact original digest; a new healthy host becomes ready and consumes the original work once. |
| SQL altered digest | Same, using a new native provider/document-store root each time so no initialized-instance flag bypasses the journal. | Same independent failed-state, restoration, cold-host and exact-work criteria; use the actual SQL migration digest diagnostic. |

## Native barriers and error attribution

Use only owned disposable databases. PG trigger/function objects live in a
separate fixture schema, match the two unique application tags and selected
schema/DDL statement, and wait on compatible shared advisory locks while the
controller holds the exclusive key. The barrier proves in-flight commands,
not that an internal catalog insertion collided. Native virtual transaction
plus transaction start is valid; if the fixture allocates a transaction ID,
label it fixture-assigned and do not infer staged business writes from it.

Release in finally and join both starts, including expected failures. Distinguish
the observed barrier from the eventual failing statement: a journal-gated root
can fail later in migration DDL or the migration journal insert. Do not infer
the failure stage from the row name.

A permissible PostgreSQL loser requires the exact stage, SQLSTATE, constraint,
target object/namespace and SQL context. Examples that need actual evidence
include `23505` on the journal PK for `001_initial`, or the catalog type/relation
unique index with the known conflicting name and selected namespace OID.
Use disposable connection error detail if needed. `42P07`/`42710` are not
pre-approved merely by code: identify the named expected object and actual stage.
Keep unfamiliar diagnostics unclassified for diagnosis. No catch-all error,
timeout, cancellation, deadlock, permission error, digest mismatch or framework
exception can earn the allowed-loser outcome. It is also valid for both starts
to succeed. No failure is required.

SQL's weaker barrier claim is deliberately precise: both roots wait behind the
fixture lock, then use the existing production migration lock. Do not claim
observed A-holds/B-waits serialization unless that relation is independently
measured with an additional late DDL gate.

## Complete schema and cold positive oracle

Record the exact embedded migration identity and canonical content hash. PG
normalizes CRLF and lone CR before SHA-256; SQL hashes canonical embedded SQL
before substituting its schema. Do not bless whichever digest a damaged journal
returns. Compare actual database-native object inventories with the reviewed
canonical declaration set and an independently initialized healthy reference.

Include tables/columns/order/types/nullability/defaults, primary/unique keys and
ordered columns, indexes/constraints, required sequences and ownership, plus
one correct migration row. Normalize only provider namespace/unstable native
IDs/timestamps for cross-namespace schema comparison, not missing definitions.
Keep a named missing-index/catalog mismatch control and a restored positive.

After both competing roots stop/dispose, a fresh compatible host must perform
a real public workflow start and independent readback with exact identity,
business value and terminal facts. Root construction or schema count alone is
not readiness or usable persistence evidence.

## Bad-digest admitted-work schedule

Seed an actual native START transition and its real pending continuation before
the driver can run (the P02 post-commit/pre-reply cut is adequate seeding support).
Retain its key, instance, definition/input binding, event ID, outbox ID/kind/bytes,
attempt and W. Independently prove eligibility and zero author-body execution;
an arbitrary outbox placeholder cannot establish this workflow claim.

Capture the healthy native journal/digest first. Replace only its digest with a
different valid 64-hex value, retaining identifier, appliedAt and other columns.
Register the ApplicationStarted observer before StartAsync. Use ordinary
Generic Host sequential startup and real provider/engine registrations. Compare
the actual selected provider error with `001_initial` and its changed-content
discriminator. Do not assert constructors were never invoked.

Before restoring anything, read failed state through a separate native read-only
connection: a SQL provider read can itself re-run initialization and fail on the
bad digest. Require unchanged original work and bad journal, no author effects,
no ready notification and no hidden retry or new business records.

Restore only the original reviewed digest in finally. Start a fresh compatible
host, observe its ready notification and ordinary hosted consumption. Wait for
the exact old continuation's durable disposition, one committed completion,
the original instance/start identity and one actual author effect. An effect
signal alone cannot establish durable completion. No manual Drive substitutes
for hosted recovery.

## Existing catalog regressions and controls

Freshly qualify these separately with their real boundaries:

- `WorkflowCatalogReadinessTests.DurableHost_RejectsAConflictingStagedBatchAtReadiness`.
- `DurableWorkflowCatalogTests.StagedBatch_PreflightsEveryDefinitionBeforeInstallingAny`.
- `DurableWorkflowCatalogTests.StagedBatch_RejectsFingerprintConflictWithoutInstallingAnyDefinition`.
- Adequate existing provider initialization/digest certification rows.

Challenge the real digest comparator on each provider in isolated source
candidates: the bad-digest host must no longer reject, and the named required
startup-rejection assertion must fail. Restore source and repeat the positive.
Also reject missing/empty eligible work and a removed required schema member at
their named seed/schema oracles. Compilation failures, unreached barriers,
unclassified database errors or timeout are not intended reds.

## Qualification and model decision

Retain exact compiled owners/names, native PID/session/transaction/blocker and
statement samples, original/corrupted/restored digests, schema frames, raw failed
and recovered work frames, host readiness/effect observations, all sixteen TRX
counters, actual commands/exits, joined cleanup and full source identity.
Prepared, clean committed and hosted source boundaries remain distinct.

No new finite model is proposed for conformance to the existing initializer and
readiness protocol. A repair introducing a distinct ordering protocol reopens
the design/model gate before implementation. This design authorizes no schema
upgrade/backfill, rolling mixed-writer compatibility or production deployment.

## Native implementation refinement (same reviewed scope)

The SQL native sampler observes the actual exclusive wait queue: B can be
soft-blocked by queued A, while A waits on the fixture controller. Require both
WAIT rows to match the controller's GRANT resource/database/principal and native
transactions, and require the measured direct-or-one-other-waiter ancestry to
reach that controller. Retain inner `xp_userlock` and the actual caller input
buffer containing `sys.sp_getapplock`. This does not claim A owns the granted
production lock while B waits. Both real first calls must subsequently be ready.

The PostgreSQL allowed-loser classification is narrowed to the actually observed
journal/events catalog-creation collisions (exact native `23505`, constraint,
namespace OID, detail and losing tagged backend's CREATE statement), or the exact
`001_initial` journal duplicate INSERT with its own diagnostic. Unfamiliar
outcomes stay unclassified. The complete schema plus successful fresh host
retry remains the requirement; neither first-start failure is called a runtime
contract defect. Pin canonical `001_initial` digests separately from the loader:
PG `09b689c3886cfebc4be682c404f27104721eda4a893e0bb65e64146e61f8f000`;
SQL `530f917a54e378bc4826fddbfb4f732f4c2e07f7301ed59d4d6d3902882e69bc`.
