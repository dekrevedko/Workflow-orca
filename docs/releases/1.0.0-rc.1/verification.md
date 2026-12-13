# Engine verification for RC1

A workflow can run a step twice after a worker loses a lease. The correctness question is which attempt committed, which timers and outbox entries became visible, and how the application handles repeated external effects. The [delivery guarantees](../../production-readiness.md#delivery-guarantees) explain the application’s responsibilities.

## Start with the failure you care about

| Failure | Ephemeral | Durable |
| --- | --- | --- |
| Duplicate delivery | [FsCheck wait histories](../../../verification/engines/WaitProperties/README.md) cover rollback, active ownership and key reuse. | [Append histories](../../../verification/engines/AppendProperties/README.md) check replay, competing writers and timer and outbox visibility. |
| Timing race | [Coyote schedules](../../../verification/engines/CoyoteProbe/README.md) explore event versus timeout, cancellation, shutdown and capacity. | [Continuation histories](../../../verification/engines/LeaseProperties/Program.cs) test stale claim disposition after takeover. |
| Broken protocol | [TLA+ wait ownership](../../../verification/tla/wait-ownership/full-bound-results.md) checks finite safety and conditional progress. | The [focused TLC runner](../../../verification/engines/Invoke-ProtocolChecks.ps1) selects lease and overlap profiles with expected outcomes. |
| Restart or changed history | In-memory lifetime ends with the host. | [Lean DAG proofs](../../../verification/lean/TRACEABILITY.md) specify the model assumptions. [Production histories](../../../verification/lean/PRODUCTION.md) compare C# behavior with the model and cover selected restart cases. |

## What the earlier campaign established

The [engine verification work](https://github.com/dekrevedko/Workflow-orca/pull/69) ran 6,200 generated cases across two seeds, seven negative controls, 425 ephemeral and 100 durable controlled paths, and 100 ordinary shutdown iterations. TLC completed nine normal profiles and exposed 17 expected witnesses or injected violations. For each of the in-memory, PostgreSQL and SQL Server providers, the extended checks covered 24 ordinary append histories and 24 competing-owner races.

A separate [mutation campaign](../../../verification/engines/check_mutations.py) detected 13 selected faults in disposable production sources at `28a1fe49`. The [full hosted run](https://github.com/dekrevedko/Workflow-orca/actions/runs/48959117501) exercised the merged engine checks at `71d8ba9b`. The earlier [36 roadmap cases](../../implementation/tla-coverage-progress-2026-12-06.md) include inventory and review work.

## Reproduce or investigate

Use the [runner instructions](../../../verification/engines/README.md) to choose a suite. Preserve the revision, local changes, seed, reduced history and any scheduling trace. The [RC source run](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075953822) uses `98036f1c`. The [Lean DAG workflow](https://github.com/dekrevedko/Workflow-orca/actions/runs/49078551525) passed its verification, mutation and distributed jobs on the same source revision. Source checks are separate from the [package and native qualification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075528032).

Strict Coyote coverage uses a resident lane. The actual cancellation task during concurrent eviction can escape scheduler control. Native runs exercise that boundary but cannot exhaust the possible schedules. For coverage limits, see the [OpenSpec crosswalk](../../../verification/engines/Coverage.md).
