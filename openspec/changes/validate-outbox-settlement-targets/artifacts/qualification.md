# Local qualification

This is local evidence. Nothing here was published. The first section covers the branch after it took master with PR 146. The sections after it describe the earlier Section 4 candidate, which was based on the head of PR 145.

## After taking the merged PR 146

Master at `eccee41d` contains PR 146. It was merged into this branch, and the inventories, pins and provenance were regenerated from the combined tree. No product source conflicted. The product difference from master is exactly the outbox change, and [the combined record](combined-openspec-provenance-2026-12-27.md) shows how the two contracts stack. The candidate was built with warnings as errors.

| Suite | Passed | Failed | Not run (explicit) |
|---|---:|---:|---:|
| Core | 458 | 0 | 0 |
| Ephemeral engine | 754 | 0 | 0 |
| Durable engine | 442 | 0 | 0 |
| Acceptance | 44 | 0 | 0 |
| Provider certification | 743 | 0 | 1 |
| Hosting | 212 | 0 | 67 |
| PostgreSQL provider | 786 | 0 | 5 |
| SQL Server provider | 815 | 0 | 5 |
| Integration | 419 | 0 | 2 |

The settlement and historical-state cases inside those suites passed: 238 for InMemory and the reusable test store, 298 for PostgreSQL and 249 for SQL Server. All 60 explicit two-host hosting cases passed again.

Both confirmation races ran again. The two-process and autonomous repair cases passed on PostgreSQL and SQL Server, 4 each, and the R06 lane passed on all three providers.

The issue 77 controls ran again. All 25 protected transaction cases passed, including the held tickets without proof and the trusted stop that drains waiting work. The separate two-host invoice replay passed in 3 of 3 runs of 16 invoices each: 48 distinct events in total, no reserved units and no queued requests at the end.

All 17 guard, runtime and control lanes have a passing run on this source, including D07 without a database. D03, D05 and D06 each run their runtime and control parts in one lane.

### Failures during these runs

Each result above comes from a complete run. Earlier runs on the same tree failed as follows.

| Run | Failure | Later run |
|---|---|---|
| R05 runtime, twice | `DeadlineBeforeTombstone`, then `TransferredThrottleTerminatedBeforeEntry`, SQL Server | Passed alone |
| R06 runtime, once | `ResourceConfirmation_LiveQuarantineMismatch`, SQL Server | Passed |
| R03 runtime, once | `ResourceGrant_ActiveWinnerRetainsTicket`, SQL Server | Passed alone |
| Integration, once | 25 timeouts or cancellations while other suites started containers | Passed alone |
| PostgreSQL provider, once | 2 timeouts or cancellations in the same period | Passed alone |
| SQL Server provider, once | `Governance_LiveOwnership`, `ChildExpiry` | Passed |

`DeadlineBeforeTombstone` and `ResourceConfirmation_LiveQuarantineMismatch` stopped at the same point. The lease was held and the step was admitted but not entered. A follow-up segment has a one-second limit. Two instrumented failures of `DeadlineBeforeTombstone` took 1.3 and 1.4 seconds there, 40 milliseconds apart in separate processes. The engine then leaves the step for a later drive, but the test awaits one drive. Forcing that limit to expire produces the same two failures on a copy of master with the same timing probe. The engine and test files on this path are identical to master.

`DeadlineBeforeTombstone` was then run on both trees side by side. The first 16 runs on each used unmodified builds, and the rest used copies of both with the same timing probe. Three runs on each also limited the database container's CPU, and none of those failed. A run in which the container did not start is not counted. Over all such runs it failed 4 of 109 times on this branch and 0 of 110 times on master. The four failures came in two small early sets. The last set alternated the trees under equal load, 64 runs each, and neither failed. Its 384 follow-up checks per tree had medians of 41 and 40 milliseconds and maximums of 141 and 154. The change does not slow this path, but why the failures all fell on this branch was not explained.

`ChildExpiry` failed after the integration and PostgreSQL suites had finished, while only SQL Server shards were running. This and the other SQL Server failures were not traced. Their tests also await one drive and then require a final state.

## Settlement and historical-state cases

The candidate was built with warnings as errors.

| Store | Cases | Failed |
|---|---:|---:|
| InMemory and reusable test store | 238 | 0 |
| PostgreSQL | 298 | 0 |
| SQL Server | 249 | 0 |

[Settlement enforcement](settlement-enforcement.md) and [historical states](historical-states.md) describe the cases and their negative controls. Every affected path has one: the target check on each store, both PostgreSQL settlement statements, early refusal before an expired claim is retired, maintenance inspection, settlement from an unrecognized state, PostgreSQL state names, and both DAG cleanup rules.

## Suites

Each suite was split into shards, and the runner checked that every discovered case ran once. Cases marked explicit are separate campaigns and are covered below. After these runs one documentation comment and the PostgreSQL reading of stored states changed, together with outbox tests that the table above covers. The PostgreSQL suite therefore ran again on the final source, and its row shows that run.

| Suite | Passed | Failed | Not run (explicit) |
|---|---:|---:|---:|
| Core | 458 | 0 | 0 |
| Ephemeral engine | 739 | 0 | 0 |
| Durable engine | 441 | 0 | 0 |
| Acceptance | 44 | 0 | 0 |
| Provider certification | 695 | 0 | 1 |
| Hosting | 212 | 0 | 67 |
| PostgreSQL provider | 778 | 0 | 5 |
| SQL Server provider | 760 | 4 | 5 |
| Integration | 417 | 0 | 1 |

The four SQL Server failures came from a host that also ran several other database suites:

- `ResourceSettlement_Protocol` for `TransferredThrottleExpiresBeforeEntry` and `TransferredThrottleTerminatedBeforeEntry`, and `Governance_LiveOwnership` for `ChildExpiry`. The workflow was still running when the test read its final state.
- `ConcurrentBatchesKeepEachIssuedTurnAndPreserveSiblingOrder`. A SQL command reached its five-second limit.

Unmodified master was then run beside this branch. Under load the last case failed five of six times on each tree. One throttle case failed once more on this branch and then passed in every paired run on both trees. With the host quiet, all four cases passed twice on each tree. None of the four requests a refused outcome. The failures follow host load, not this change. The cause of the timing sensitivity was not investigated here.

### Two hosts

The 60 explicit hosting cases that need a database and separate host processes ran on Windows before the PostgreSQL state-name change. All passed.

| Cases | Passed | Failed |
|---|---:|---:|
| DAG child start, cancellation, reconciliation and process restart | 20 | 0 |
| Lease confirmation repair and process restart | 8 | 0 |
| Step outcome after a process restart | 8 | 0 |
| Protected step lease recovery | 24 | 0 |

The issue 77 protected transaction replay in the integration project also ran on the final source: 23 passed. Its three-worker load case stays skipped here, as on master, because PR 146 enables it.

The other explicit cases are the provider restart workers and long campaigns, which their own runners start.

## Compatibility

- The public API guard passes without a baseline change. The port gained documentation only.
- No schema, migration, stored enum value or enum member changed.
- The ordinary settlement on PostgreSQL is still one statement.

## Guards and mutation lanes

These ran in Linux containers from a clean commit of the candidate source.

| Lane | Result |
|---|---|
| Developer-surface guards | Pass |
| D03 continuation, D05 replay and D06 lifecycle: runtime and source controls | Pass |
| P04 provider restart and SQL Server write-lifetime controls | Pass |
| R04 wake, R05 settlement, R06 confirmation and R07 management controls | Pass |
| R05, R06 and R07 runtime | Pass |
| R04 runtime | Failed twice under load, then passed in every quiet run |
| D07 hosting, cases without a database | Pass |

R04 failed one SQL Server case in each of two runs, and not the same case: `SqlServerLateProtectedStep` once and `RearmDuplicateTransfersNextEvent` once. Between six and eight other database suites shared the host. The second case took 16 seconds and read its workflow while it was still running. With the host quiet, three consecutive runs of the lane passed on the same build. An owner renews every 10 seconds, so a slow drive that gives up its ownership would leave this state, but that explanation was not proven. Neither case requests a refused outcome.

OpenSpec 2.4.0 strict validation passes for all 65 items. `check_resource_inputs.py` confirms the R01 to R07 inputs and their script pins.

## Not run here

- Loopback-proxy cases cannot run inside the local containers. They ran on Windows as part of the suites above.
- The Lean, TLA+ model and wider engine campaigns have no changed input from this work.
- Release, package-cutover and hosted CI jobs need publication.
