# Local qualification

This record covers the Section 4 candidate on this branch, which is based on the head of PR 145. It is local evidence. Nothing here was published, and the branch does not yet contain the PR 146 commits.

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
| Durable engine | 441 | 0 | 0 |
| Acceptance | 44 | 0 | 0 |
| Provider certification | 695 | 0 | 1 |
| Hosting | 212 | 0 | 67 |
| PostgreSQL provider | 778 | 0 | 5 |
| SQL Server provider | 760 | 4 | 5 |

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
| D07 hosting, cases without a database | Pass on the previous candidate |

R04 failed one SQL Server case in each of two runs, and not the same case: `SqlServerLateProtectedStep` once and `RearmDuplicateTransfersNextEvent` once. Between six and eight other database suites shared the host. The second case took 16 seconds and read its workflow while it was still running. With the host quiet, three consecutive runs of the lane passed on the same build. An owner renews every 10 seconds, so a slow drive that gives up its ownership would leave this state, but that explanation was not proven. Neither case requests a refused outcome.

OpenSpec 2.4.0 strict validation passes for all 65 items. `check_resource_inputs.py` confirms the R01 to R07 inputs and their script pins.

## Not run here

- Loopback-proxy cases cannot run inside the local containers. They ran on Windows as part of the suites above.
- The Lean, TLA+ model and wider engine campaigns have no changed input from this work.
- Release, package-cutover and hosted CI jobs need publication.
- After PR 146 merges, this branch must take the new master. Its inventories and pins must be regenerated from the combined tree. Both confirmation races and the issue 77 replay controls must be run again.
