# V1 admission work remaining after the outbox correction

This review uses [master at 2a24079c](https://github.com/dekrevedko/Workflow-orca/commit/2a24079cdb73405eb8f24cc9b07037058ccdcc5f). [PR 155](https://github.com/dekrevedko/Workflow-orca/pull/155) restricts outbox settlement and preserves historical data. It leaves ordinary execution resource admission unchanged. The [v1 criteria](../../../../docs/specs/12-acceptance-criteria.md) are AC-701 through AC-706.

## Engine boundary

The [Ephemeral coordinator](../../../../src/OrcaCore.Engine.Ephemeral/Governance/LocalResourceBudget.cs) owns its class counts, tentative starts, lane rotation, monotonic time and the physical return callback. [Durable registration](../../../../src/OrcaCore.Engine.Durable/Definitions/DurableDefinitionRegistry.Resources.cs) accepts built-in distributed resource profiles. Its stored profile includes numerical limits. The Durable local contract allows different host capacities, so installing a distributed profile with a different name would give the wrong behavior.

For example, two compatible hosts with a four-slot local ceiling can each admit four orders. The same hosts with a shared distributed ceiling may hold four valid grants between them. If a host loses its connection, a body can physically outlive the distributed grant. The application still owns the connection and business transaction. Leave protected effects on their evidence-based recovery path.

## Task disposition

The [bounded model](../../../../verification/tla/ordinary-admission/README.md) covers 3.1. The following rows describe what would close the other twelve tasks. The status of a previous experiment alone cannot close a row.

| Task | Existing evidence | Remaining check |
|---|---|---|
| 3.2 | [Ephemeral admission](stage-23-implementation.md) and [Durable role checks](stage-26-host.md) | Combine local budget accounting with Durable intent, release-before-publication recovery and cancellation. Check physical return after timeout, restart, drain and distinct hosts. |
| 3.3 | [Distributed parking](stage-25-parking.md) | Exercise path limits, ForEach membership, DAG children, siblings, throttle conflicts and several waiters in the same instance together. Demonstrate free worker visits. |
| 4.2 | [InMemory and PostgreSQL transactions](stage-24-transaction.md) | Inject the remaining failures from the [matrix](qualification.md#failure-matrix-for-implementation) and reconcile effects, reservations and waits independently. |
| 4.4 | Confirmed distributed authorizations preserve the existing deadline. | Reconcile a tentative local debit by exact identity after ambiguous writes, including caller cancellation. Test a positive reply after a full rate window, definite rejection, fresh dispatch and physical return. |
| 4.6 | [Provider integration review](provider-integration.md) | Verify actual independent appends during catalog creation, conversion, cancellation and recovery. Exercise lock conflicts, timeout, rollback and lost replies on each provider. |
| 6.1 | [Durable worker guide](../../../../docs/developers/durable-worker.md) | Complete the policy migration guide and operator steps for clock faults, partitions, lost replies, hung work, incompatible workers and rollback. |
| 6.2 | [Example outlines](examples.md) and [bank harness](../../../../tests/OrcaCore.ProviderCertification/DistributedResourceCertification.cs) | Build package consumers for orders and bank work with two named step types, ledger assertions and a replacement-host script. |
| 6.3 | [Rolling limits and class tests](../../../../tests/OrcaCore.Engine.Ephemeral.Tests/Governance/ExecutionResourceTests.cs) | Run total, lane, combined and slow-class examples on virtual time and across a real minute. Contrast two slow slots within a four-slot total with independent keys. |
| 6.4 | [Advanced allocation and protected rendering](examples.md) | Exercise the packaged extension interface and separately demonstrate the evidence required to settle a protected effect. |
| 7.1 | [Protected confirmation integration](stage-2-confirmation-integration.md) and [worker controls](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface/HostedPolicyTests.cs) | Preserve #77's missing-proof and trusted-stop cases. Compare eight active jobs with two active plus six parked for #126. Replay the unpaced #76 DAG case with unrelated work. Include cancellation, lost acknowledgements and stale dispatch. |
| 7.2 | [Live provider runs](stage-27-live.md) and [replay investigation](second-entry-investigation.md) | Cover remaining crash, contention and uncertain commit schedules. Retain raw measurements for each provider and investigate unexplained entries. Use the [matched measurement contract](stage-23-contract.md#measurement-contract). |
| 7.3 | [Endurance and rollback plan](qualification.md#provider-proof-and-proposed-release-gate) | Freeze the exact candidate packages, run the agreed endurance campaign, reconcile grants, waits and effects, rehearse rollback and obtain independent release review. |

## Implementation dependency

Tasks 3.2 and 4.4 meet at the provider response. The [current commit pipeline](../../../../src/OrcaCore.Engine.Durable/Execution/DurableCommitPipeline.cs) checks an ambiguous distributed write on the caller path when cancellation has not been requested. A local tentative start must remain reserved if the caller exits before the result is known. Reconcile off the worker visit. A rejected write restores capacity, a confirmed one retains a full local interval from observation, and a replay cannot enter user code. Releasing on cancellation alone can oversell the local limit.

Keep the registration rejection until the new path is available. A host restart should reconstruct the exact durable re-admission intent while starting fresh local counters. The [typed service link](typed-resource-binding-review.md), [operation boundary](../../add-managed-resource-integration/proposal.md) and [predictive scheduling](../../plan-resource-aware-scheduling/proposal.md) remain separate from this scope.
