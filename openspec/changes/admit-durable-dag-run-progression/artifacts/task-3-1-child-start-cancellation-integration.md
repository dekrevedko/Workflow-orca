# Task 3.1 child-start cancellation integration

The local integration combines the reviewed source closeout at
`1d54fcbe86cb8a7a10df62c74e9d1bc252f3a58d` with the verification changes from
[PR #44](https://github.com/dekrevedko/Workflow-orca/pull/44) at
`a2cdb5845c309cfcb04170fc4618afff9cfeb61e`. The merge leaves the production
source identical to the first parent. The five overlapping files were the
Section 7.20 ledger, declaration crosswalk and guard, TLA runner, and model
alignment review. Section 7.20 now accounts for 576 physical test files and
2,011 declarations, including 420 active files and 1,323 active declarations.
The ordinary Hosting suite stays at 171 cases. Its current inventory excludes
the eight explicit database cases and their two process-entry helpers.

## Compiled DG-P11 cases

The Release build passed with warnings treated as errors. Both real
providers passed all four explicit cases in `DagChildRecoveryTests`.

| Scenario | PostgreSQL | SQL Server | Witness |
| --- | ---: | ---: | --- |
| `ChildStartCancellationProcessRestart` | 2 | 2 | Stop a process at the durable handoff and restart it in each continuation/cancellation ordering. Check the stable child start, the authoritative success or cancellation join for the chosen ordering, and absence of a sibling start. |
| `ChildStartCancellationOverlap` | 2 | 2 | Pause after attempt admission, or inside the body. Finish cancellation, then allow the admitted attempt to enter or return. The ordered journal, unchanged cancelled checkpoint and absent output distinguish physical body execution from a committed success. |

The same integration passed the 19 ordinary child-recovery cases and five
focused inventory and slice guards. The existing
[public cancellation qualification](task-3-1-public-cancellation-lane-qualification.md)
covers the remote public barrier, slot retention and role-free join. The
source closeout also binds poison, replay and quarantine controls.

Cancellation prevents subsequent sibling admission. An already admitted
attempt may physically enter or return after child cancellation. Its result
cannot replace committed cancellation, and the parent waits for authoritative
join. External effects from that attempt are outside these assertions.

## Model checks

The pinned TLC child-start cancellation source profile explored 409 states,
174 distinct, and discharged all configured properties. Five schedule
witnesses and five mutants produced their expected counterexamples. The
existing child-join model also passed all six normal profiles and detected
all 13 expected counterexamples. The model results and the real database
tests cover complementary parts of DG-P11.
