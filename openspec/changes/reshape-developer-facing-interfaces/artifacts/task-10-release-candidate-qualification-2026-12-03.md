# Task 10 release-candidate qualification and independent re-review

- Date 2026-12-03
- Source `53373fd6dc65791993d90dff1dbf77dbe019efb0`, tree `39feb85e019b9cc45c58639103ad8aa03c615f15`
- Base `a9f0a25e0d33cc7cffab5410cc18e4783d2048e0` on `master`

This is local verification of the selected v1 source. The local merge includes the reviewed
DAG cancellation branch from PR #44. The hosted PR and published preview are distinct
targets. The documentation and task-accounting successor was reviewed separately.
[Documentation reconciliation](task-9-documentation-reconciliation-2026-12-03.md) ·
[Published preview.3](../../../../docs/releases/0.1.0-preview.3/published-2026-10-29.md)

## Results

| Lane | Outcome |
| --- | --- |
| `dotnet build OrcaCore.slnx -c Release -t:Rebuild -warnaserror` | 0 warnings, 0 errors |
| Core, Ephemeral, Durable | 408, 691, 266 passed |
| Acceptance and in-memory provider certification | 44 and 315 passed |
| Ordinary Hosting | 161 non-Docker, 10 Docker |
| PostgreSQL, experimental SQL Server, Integration | 338, 304, 11 passed in order |
| Infrastructure | 329 passed on reviewed documentation and task-accounting successor `e9ca4396` |
| Engine line coverage | 88.4224%, 20,010 of 22,630 lines, above the 75% gate |
| Phase 0 package feed | 12 packages at `0.0.0-phase0`. All 9 green PackageReference fixtures built |
| Compile fixtures | Positive authoring and Section 7B compiled. Each of the source and packed product fixtures rejected 26 forbidden calls. Incomplete-package and invalid-retention controls failed as expected. |
| Packed runtime | Ephemeral output 42, DAG dependent output 42 and cancellation, three companion report/stop cases, and the durable approval/outbox journey |
| Real Kubernetes companion | 2 passed on Docker Desktop Kubernetes 1.36.1 and PostgreSQL 16 with verified candidate package bytes |
| Task 8.10 current-source binding | 34 criteria, 94 compiled rows and both packed journeys on the exact source tree |
| Strict OpenSpec | reshape, DAG progression, durable state unavailability, concurrency limits and downstream harmonization passed |
| Additional samples and smoke | Structured join and ordered ForEach, approval dispatch order, four dashboard routes, and benchmark smoke |

The SDK pin was used without editing `global.json`. The additional requirement-filtered
runs passed 46 Core, 37 Ephemeral and 1 Durable case (CR-009a, CR-014a, AC-028 and AC-029). Normal lanes grant passing credit only
to executed tests. The ordinary provider lanes excluded one explicit benchmark on each store and two database worker entry points per SQL store. In-memory also excluded the separately invoked old-binary worker. The Hosting inventory excludes 52 explicit case names from ordinary credit. The 14 historical ExpectedRed rows separately failed
on missing exact driver registration, with zero passing rows. The compile fixture
ExpectedRed lane has zero remaining cases.

The first Infrastructure run at the source commit passed 328 of 329. Its single failure
was the hard-coded task count predating the completed Section 8 and sample work. The
successor updates the expected ledger without changing executable product tests. The
Phase 0 feed guard verified all package implementation assembly bytes against the
current Release build. Exported-signature, forbidden-family, declaration inventory,
semantic-value, reference-graph, migration and provider-role guards apply to those
assemblies. The package contains the real `OrcaCore.dll` application surface and
has the exact twelve-package closure. The release-candidate pack also verifies SHA-256,
repository and source identity, expected rejection controls, and SQL Server's
experimental description. The release metadata retains the explicit prerelease limits.
The corrected description was independently checked across all twelve manifests in
`183360d170490ab6f89ac48dc4f68a6278bb91dd` and its packaged runtime journeys were repeated.

## Historical review findings

Section 7 is 39 of 39 complete, including Section 7A at 11 of 11 and Section 7B
at 12 of 12. The August 1 rejected target remains a historical review. Run the current
tests rather than applying its counts to this tree.
[August 1 findings](../../../../docs/review/developer-facing-interface-section-07-final-independent-exit-review-verdict-2026-08-01.md) ·
[August 18 approved checkpoint](../../../../docs/review/developer-facing-interface-section-07-task-7-22-exit-independent-review-verdict-2026-08-18.md)

| Finding | Current disposition and evidence |
| --- | --- |
| P1-A, P1-B, P1-C | Section 7A/7B approved and complete. Strict live OpenSpec and canonical provenance checks cover the reconciled downstream change and Section 7B. |
| P1-D | Exact project/friend and public authoring boundary guards cover typed compiled authoring. The supported DAG and structured examples exercise it through public types. |
| P1-E | Real PostgreSQL greenfield schema guards and the full provider-native lane pass. Test/upgrade procedure uses the reviewed schema boundary. |
| P1-F and P2 public exclusions | Exported API snapshots, typed construction, exact diagnostics, forbidden calls, product and packed assembly checks pass. The typed state exception is an approved public addition. |
| P1-G and P2 packed comparison | Fresh local feed, normalized package source record, independently matched DLLs and fresh-cache executable consumers. |
| P1-H | The exact release suites include journal fencing, fake-time deadlines and lease races. The separate subprocess qualification exercises both engines' restart and cancellation orders. |
| P1-I | The inventory accounts for 578 files and 2,014 declarations, including 422 active files with 1,326 declarations. The 688 compile-excluded declarations retain their reviewed dispositions. Task 8.10 uses a checked compiled catalog and individual outcomes for 34 acceptance criteria. Excluded files and old waivers receive zero executable credit. |
| P1-J | `OperationalTelemetryAndMaintenanceTests` checks structured logs and provider-backed gauges. Native suites verify authoritative statistics, purge, and maintenance under concurrent commit. Application management remains the typed narrow public surface. |
| P1-K | PostgreSQL and SQL Server both have real-engine correctness evidence. PostgreSQL is the production target and SQL Server is experimental with shared workflow/governance documents. |

Section 7B governs the permanent versioned event contracts and routes, durable inbox
acceptance, explicit provider and dispatcher roles, and application configuration.
App-authored `Publish` uses the durable outbox. External delivery remains at least once.
The earlier unversioned direct calls, no-persistence assumption and catch-all engine
registration are superseded. The package and typed sample verification includes
definition-less ingress and dispatch through the owning runtime lane.

## Historical scenario-driver dispositions

These driver inventories retain their original strict assertions. The following named
successors carried current behavioral evidence. No historical driver is reported as passing.

| Historical driver | Current executable witness |
| --- | --- |
| 3.8 `ephemeral-cast-free-output` | `EphemeralWorkflowFacadeTests` and packed ephemeral example |
| 3.8 `durable-wait-output` | `DurableWorkflowFacadeTests` and `DurableOutputObservationTests` |
| 3.8 `scheduler-post-wait-lease-validation` | `CompanionTerminalReportTests`, packaged companion and real cluster reports |
| 3.9 `ambiguous-create-or-observe` | `CompanionReplayCertification` on both SQL engines simulates a created Job with a lost response and checks stable identity and specification. The real-cluster sample separately checks repeat create and changed-manifest rejection |
| 3.10 `friend-and-child-opacity` | `DagContractGuards`, public signature snapshots and compiled package reference guards |
| 3.10 `valid-independent-node` | `DagFacadeTests` mapping and child outcomes plus the typed resultless diamond |
| 3.10 `parked-node-admission` | Typed diamond on both SQL engines with restart, occupied admission and concurrent prerequisite completion |
| 3.10 `missing-duplicate-mapinput` | `DagAuthoringBehaviorGuards` |
| 3.10 `typed-registration-start-reopen` | `DagFacadeTests`, shared `DagFacadeCertification` and packed DAG |
| 3.10 `stable-child-reattachment` | DAG crash handoff, mixed outbox/lineage and typed diamond process cases |
| 3.10 `ordered-snapshot-output-wait-cancel` | `DagFacadeTests` child outcomes, mixed cancellation and terminal observation |
| 3.10 `opaque-direct-output-validation` | `DagFacadeTests.MappingScope` and `DagMappingCompileTests` |
| 3.10 `fixed-codec-input-once` | `DagCrashHandoffScenario` and `DagDiamondScenario` |
| 3.11b `terminal-report-inside-lease` | `CompanionTerminalReportTests` and real-cluster original ticket and stop confirmation |

[Exact DAG acceptance cases](task-8-10-compiled-acceptance-map.md) ·
[Child-start cancellation integration](../../admit-durable-dag-run-progression/artifacts/task-3-1-child-start-cancellation-integration.md) ·
[DAG qualification](../../admit-durable-dag-run-progression/artifacts/task-3-1-final-qualification.md)

## Re-review and release boundaries

The requested independent re-review took the final v1 public surface, versioned
messaging and explicit application composition as its scope. It examined the typed state
error and cast-free DAG facade, the definition-less callback, the dispatcher role, package
closure, and the boundaries of the source, package and native evidence.

The independently executed source review approved `53373fd6` after 136 Release
cases passed with zero failures or skips. The reviewer reproduced the approval journey,
verified all twelve package identities and inspected callback registration, stable
outbox event IDs and dispatch settlement. The stale description follow-up went through
its own independent pack and validation. No release-blocking source finding remained.

For the next published candidate, repeat hosted CI and all six exact-feed native cells
on Windows Server 2025 and Ubuntu 24.04. The prior passing native run applies to
`057ec062`. EKS identity/discovery and deployment remain separate from the local
Kubernetes evidence. SQL Server promotion needs native indexed ordinary workflow and
governance storage and a measured mixed-load envelope. The 80,000-entry ephemeral
expiry wave and 32-attempt governance contention behavior remain measured limits.
[Readiness and measured limits](../../../../docs/production-readiness.md)
