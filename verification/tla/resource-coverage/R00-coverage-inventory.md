# R00 resource-governance inventory

Entry source a15d38ca1b603726ac5057e608001331281e4372, tree
5aacce58af8e983209cd9867dddce4f5e90c0b77; master ed1caad9 integrated.
Branch codex/resource-governance-tla-coverage, C:/oc-resource-tla-plan.
[Plan](../../../docs/implementation/tla-resource-governance-verification-plan-2026-11-29.md),
[discovery metadata](R00-evidence.json), [R01 design](R01-atomic-admission-design.md).
Status: source inventory and compiled discovery complete; Astra 6.2 inventory/design review approved. No new
TLC/runtime execution is inferred from this inventory or prior area qualification.

## Normative ownership

`durable-runtime` owns lexical occurrence/token identity, atomic mixed-pool requests,
request normalization/unknown names, fiber parking, four workflow/governance barriers,
checkpoint-conditioned admission, capacity debt, release/adoption and quarantine.
`management-and-querying` owns public pool/lease management and confirmation outcomes.
`quality-and-verification` owns the source/provider/barrier certification requirements.
`runtime-resource-governance` owns transient limits and their separation from durable
leases. Numbered driver/management/acceptance and §17 selected-mode contract are
cross-references, not substitutes for the actual owning clauses.

Durable FIFO is partition-wide: skip ineligible closed owners, but the first live
complete request that cannot fit blocks younger requests, even on disjoint idle
pools. Shrink may create debt; it revokes no tickets. Progress after upsize/release
depends on complete requests fitting and the stated external/scheduling assumptions.

## Current execution and provider paths

The selected host replaces IResourcePoolStore with SerializedResourceGovernanceAggregate.
Its detached full-state governance record owns queues, all pool tickets, review
marks, resize bindings, confirmation bindings and tombstones. AcquireAsync guards
both immediate-grant and queue-add proposals against observed owner checkpoints.
Release/resize promotion guards every selected scoped owner, not all unpromoted
waiters. Governance and workflow versions are distinct authority domains.

ICheckpointGuardedResourceGovernanceStore.AppendIfCurrentAsync must validate the
whole supplied checkpoint map atomically with the expected-version append.
InMemory uses WithCurrentCheckpoints; PostgreSQL locks the partition and sorted
checkpoint rows in one transaction; experimental SQL Server uses its workflow and
governance state documents in one transaction. Standalone provider pool stores and
selected hosted aggregate paths are separate test subjects.

Reconciliation/driver/confirmation paths must retain exact original token, instance,
holder, ticket ID, pool, units and provider generation. Missing provider tickets
produce LeaseLost; missing scoped obligation metadata parks before the body with
Poison while reservation remains held. Neither means silent reacquisition.

## Actual compiled discovery

Release -warnaserror build passed at entry with0 warnings/errors (SDK10.0.403).
MSBuild Compile items and native --list-tests were captured for seven projects.
All counts below are discovery, not passing runtime executions. Heuristic matching
of resource-related names is retained only to aid manual selection.

| Project | Compile items | Discovered identities |
|---|---:|---:|
| Engine.Durable.Tests |34|264|
| Hosting.Tests |30|185|
| ProviderCertification |33|178|
| Providers.PostgreSql.Tests |10|194|
| Providers.SqlServer.Tests |8|161|
| Engine.Ephemeral.Tests |39|691|
| DeveloperSurface.Guards |54|338|

Hosting discovery includes explicit controller/worker rows: ordinary143 and42
default explicit NotExecuted rows were distinguished in the previous area. Select
real process controllers deliberately; never give top-level worker entrypoints
passing coverage credit. Guards338 includes dispositions beyond Infrastructure324.

Legacy DurableLeaseExecutionTests, PoolAcquisitionTests, DurableResourcePoolStateTests,
DurableResourcePoolCommitEffectsTests and DurableResourcePoolManagementTests are
excluded by the current project; similar filenames are not execution evidence.

## Existing proof and correspondence matrix

| Obligation | Existing anchor | Remaining question / case |
|---|---|---|
| Normalized requests, unknown pools, scope/fiber policy | Public behavior/provider scenario hosts; owning durable-runtime clauses | Verify actual compiled assertions and discriminating schedules, R00/R01/R05. |
| Atomic multi-pool reservation | Section7 fifo-atomic-grants, held two-pool restart | Section7 uses an unscoped sequential in-memory schedule; restart begins already held. Missing scoped asymmetric admission/stale owner/partition-CAS and no partial state, R01. |
| Queue/resize/debt | Resize/ResizeRaces provider certification, ResourcePoolResize | Partition-wide FIFO, mixed requirements, debt and idempotent operation binding require explicit separation, R02. |
| Grant closure/adoption | ResourceGrant_ActiveWinnerRetainsTicket and Recovery SQL methods | Four barriers, receipt/publication gaps; injected loss versus real OS death remains distinct, R03. |
| Wake/ingress/continuation | GrantWake hosted/process fixtures | Exact original grant plus event/attempt consumption and stale wake semantics, R04. |
| Protected execution/physical uncertainty | LateProtectedStep, MissingObligation, TwoPoolHeldRestart | Preserve pending callbacks/units, zero unauthorized body entry, partial historical lexical metadata candidate, R05. |
| Confirmation/receipts | LeaseConfirmationRace and barrier certification | Complete original two-pool cardinality/identity, both Released/AlreadyConfirmed, replay/tombstone precedence, R06. |
| Latest state, retry and management | GovernanceStore/Retry certification; public management | Latest versus history integrity, bounded fresh-CAS retries and actual hosted backoff distinctions, R07. |
| Installed public resource operations | KubernetesCompanion definition fixture; E/D consumer | Existing fixtures do not execute public resource management/recovery; fresh installed SQL journeys and final CI, R08. |

Source-only residual candidate for R05/R06: reconciliation and confirmation use a
nonempty lexical LeaseTickets list as the expected set. Existing two-pool tests
cover complete versus empty legacy metadata; a truncated list alongside a complete
journaled grant needs a controlled historical/corrupt-checkpoint test. Ordinary
production reachability and a product defect are not yet established.

R07 must not invent a timing guarantee: the aggregate currently bounds32 immediate
fresh-read conflict retries, the recovery driver8; HostedServiceFailureBoundary
and OrcaCoreOperationalSweepHostedService own timed failure/backoff behavior.
Experimental SQL may save its document on a conflict path; logical unchanged
stream/version is distinct from claiming no physical storage write.

## Models and routing

Five durable suites declare55 profiles:10 normal,13 mutation,27 witness,5 assumption.
Grant13, Resize10, Wake10, LateProtected7 and Confirmation15. E02 retry-capacity35
and E04 grant27 provide62 cross-mode boundary profiles. No model was newly run.

ResourceGrant and the other ownership suites abstract a single ticket/unit. Resize
has two pools but gives each waiter positive requirements in only one. No existing
model can falsify a partial write for one owner that needs both pools, or omission
of only the second selected scoped owner's checkpoint. R01 needs an independent
ticket map, real multi-pool requirements and separate workflow/governance commits.

Safety must not depend on fairness. Existing progress scopes differ: closure and
publication fairness cannot prove physical stop; late-protected work needs external
resolution; repair fairness assumes enabled repair; resize progress excludes
unbounded external churn. Keep each assumption control at its actual meaning.

The three legacy resource workflows use default PR checkout without new explicit
checkout receipts. Resize has no dedicated CI route. R08 must qualify the actual
candidate and exact suite set with strict native0/12/13, raw named failures/lassos
and completed zero-queue searches, reusing the stronger maintained parser.

All three Astra6.2 source reviews are same-authoring-session technical reviews.
Their findings establish the inventory/design target, not test execution, outside
approval, or a defect. R00 closes only after the saved R01 design is approved and
this inventory's exact claims and discovery are reviewed.

## Integration successor

Master bc6f142b is integrated at `9767308a07801bf11b4dd9e87119771b2523e8b4`, tree `a5f80bc11155b41382c0164556ca9b992e8a4491`.
The exact staged merge tree passed324 native Infrastructure assertions, strict
OpenSpec40, Release build without warnings/errors, and twelve package builds.
R00 entry discovery and older E/D evidence retain their original sources. See
[R00 review](R00-astra-review.md) and [evidence](R00-evidence.json).
