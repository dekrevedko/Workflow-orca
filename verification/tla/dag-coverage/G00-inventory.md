# G00 — current DAG coverage inventory

Inventory source: `b505c64f38d830535d429dd4fb26f9ba490df6f0`.
Status: source audit, with fresh execution results recorded separately.
The old X: Task 3.1 candidate is not the source of this branch.

## Requirements and actual implementation

| Authority / behavior | Current implementation and compiled evidence | Disposition |
| --- | --- | --- |
| CP-020/021/021a, immutable graph/input and stable binding | `OrcaCore.Dag.Hosting` facade/registry, `DurableDagFacade`, shared `DagFacadeCertification`, package fixture `DagHosting` | Substantial existing coverage; G02 adds genuinely contended relational same-key equal/divergent input. Packed relational cold recovery remains G06. |
| CP-022/026, direct dependencies, committed typed outputs, detached mapper inputs | `DurableDagMappingReader`, `DagInputMappingAdapter`, dependency-output/detachment/mapping-exception certifications | Existing native coverage; preserve null/unused-output/exception distinctions. |
| CP-023/024, one child/admission, atomic effects and runtime progression | `DurableDagAdmission`, child bridge/coordinator/engine, native DAG stores; shared creation/fenced-append tests, five healthy handoff process cuts | Existing proof at recorded sources; fresh area gates needed. |
| CP-025/027, host ceiling, retained parked admissions, authored rank and snapshots | `DurableDagRunTurns`, ready pump, `DagSchedulerTests`, capacity/retained-receipt and host-limit certifications | Captured-turn schedule explicitly in-memory only; G03 ports the actual schedule. Composite prepared-receipt question remains G04. |
| CP-028, cancellation barrier, independent child cancellation and authoritative joins | `DurableDagRunCancellation`, `DurableDagChildCoordinator`, `DurableCancellationIdentity`, `DagChildRecoveryTests` | F04 fixed; both finite models and real relational process/overlap cases exist. Do not duplicate the old repair. |
| Canonical `durable-runtime`, integrity faults and authoritative reconciliation; owning run-contract reconciliation | `DurableDagIntegrity.ReconcilePoisonAsync`; `IntegrityReconciliation_RebuildsOnlyOwningChildWorkAndReplaysOperation`; changed-output redelivery fixture | Existing corruption test ends after fault. Joined-node reconciliation currently checks terminality only; G01 investigates whether a contradictory authoritative fact can clear the fault. |
| Canonical `management-and-querying`, addressed terminal observation | `DurableDagNotifications`, observer native stores, first-usable-wake certification, public cancellation lane and observer/process cuts | Substantial coverage; G05 audits composed cursor/recipient races and assumptions. |
| Public package and cold relational execution | PackageFixtures/DagHosting uses package references with in-memory storage; `OrcaCore.Dag.ProcessProbe` exercises relational stores through project references | Distinct missing installed relational DAG boundary; G06. |

Canonical sources: `docs/specs/08-requirements-composition.md` CP-020–028,
`openspec/specs/durable-runtime/spec.md` runtime-owned DAG progression,
`openspec/specs/management-and-querying/spec.md`, and the current owning changes.
The current Task 3.1 closeout maps DG-P01–P24; Section 8.10 maps 34 acceptance
criteria to 53 scenario entries and historically executed 94 rows. Those are
historical catalog counts, not new executions here.

## Models and qualification boundary

| Module | Normal | Mutation | Witness | Explicit boundary |
| --- | ---: | ---: | ---: | --- |
| `dag-child-join/DagChildJoin` | 6 | 5 | 8 | Winning cancellation origin, first delivery/replay, legacy ambiguity, one loss/ack loss and admitted sibling; source/reference separation. |
| `dag-child-start-cancellation/DagChildStartCancellation` | 1 | 5 | 5 | Already-admitted child materialization, cancellation barrier, continuation-first/cancellation-first and admitted-attempt overlap. |

Exactly 30 current manifest profiles. Existing workflows select 12 explicit
relational cases: four join worker-replacement schedules and eight child-start
worker-replacement/overlap schedules. Ordinary test filters also select explicit
worker methods as skips; they must not count as passing native recovery coverage.

`Invoke-TlaModelCheck.ps1` checks native exit codes and named violations but only
enforces a completed zero-queue normal search for `WaitOwnershipByTarget`.
Its current DAG input capture omits `OrcaCore.Dag.Hosting`, the DAG process probe
and three provider-certification projects. Dedicated DAG workflow triggers omit
some of those inputs, use default PR checkout and do not assert ordinary TRX
name sets. G07 must bind exact profiles, source closure and executed identities.

## Compiled discovery and limits

Hosting excludes four obsolete non-DAG test files; Durable.Tests explicitly
excludes `Execution/DurableDagRunnerTests.cs`. No credit comes from those files.
ProviderCertification compiles current shared DAG fixtures, including its linked
Hosting `DagEventStoreProbe`; provider wrapper projects must actually execute
their selected methods. Build and discovery receipts will list the exact names.

No current result proves database-server restart, unbounded graphs, arbitrary
fairness or a runtime refinement. Cancellation does not prove physical body return.
Synthetic corrupt checkpoints test integrity handling and do not establish a
supported checkpoint repair operation. Peer review is within this authoring
session. G08 hosted evidence remains required for whole-area completion.
