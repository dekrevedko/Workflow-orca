# Decision inventory and review examples

Source baseline `5aa87e41`. These examples identify review cases. They are not a complete implementation matrix or a claim that any current path is defective.

## Workflow lifecycle

[LifecycleMachine](../../../../src/OrcaCore.Core/Lifecycle/LifecycleMachine.cs) owns the status and trigger lookup. [InstanceDecisionOrder](../../../../src/OrcaCore.Core/Concurrency/InstanceDecisionOrder.cs) elects an outcome under serialization. [ExecutionStatusDeriver](../../../../src/OrcaCore.Core/Execution/ExecutionStatusDeriver.cs) computes structured status from fibers and scopes. Each answers a different question. Keep all three responsibilities.

[Ephemeral validation](../../../../src/OrcaCore.Engine.Ephemeral/Execution/WorkflowLifecycleTransition.cs) throws on an invalid trigger and discards the successful target. [WorkflowInstance](../../../../src/OrcaCore.Engine.Ephemeral/Execution/WorkflowInstance.cs) also assigns statuses. Trace which pairs represent one decision and which reflect a projection. [Durable commands](../../../../src/OrcaCore.Engine.Durable/Aggregates/DurableLifecycleCommandHandler.cs) can produce events or an empty decision. [Replay](../../../../src/OrcaCore.Engine.Durable/Aggregates/DurableWorkflowReplayApplier.cs) applies committed history. Preserve idempotent commands and distinguish them from illegal raw triggers.

| Facts | Expected behavior | Failure to inject |
|---|---|---|
| Running, one branch blocks, another remains runnable | Register the branch wait and keep the instance running | Park the entire instance |
| All remaining work is blocked on committed obligations | Derive waiting from aggregate state | Let the last command alone choose status |
| Graceful cancellation accepted with unresolved work | Keep cancellation requested until required settlement, repeat idempotently | Publish final cancellation immediately |
| Prior final election exists when a deadline arrives | Preserve the earlier election and its required cleanup | Replace it with timeout |
| Workflow deadline equals decision time while termination is pending | Workflow timeout wins | Treat equality as early |
| Accepted cancellation and due step deadline with no higher priority condition | Cancellation wins and suppresses retry | Advance the timed-out step |
| Completed, late resume | Preserve the existing late-command response and reject an illegal raw transition | Reopen the instance |

Use [Core transition tests](../../../../tests/OrcaCore.Core.Tests/Lifecycle/LifecycleMachineTests.cs) and [status derivation tests](../../../../tests/OrcaCore.Core.Tests/Execution/ExecutionStatusDeriverTests.cs) as starting points. Enumerate all nine public statuses by the ten current triggers, including rejected combinations. Enumerate all 32 election inputs separately. Acknowledging cancellation and electing a final status are distinct. Do not invent missing table edges from raw assignments.

## Protected obligations

[Persisted phases](../../../../src/OrcaCore.Engine.Durable/Driver/DurableLeaseObligationPhase.cs), [live reconciliation](../../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.LeaseReconciliation.cs), [recovery](../../../../src/OrcaCore.Engine.Durable/Driver/DurableResourceLeaseRecovery.cs) and [publication tests](../../../../tests/OrcaCore.Engine.Durable.Tests/Driver/LeaseConfirmationTransitionTests.cs) anchor this slice.

| Facts | Allowed action | Negative control |
|---|---|---|
| Active holder with verified loss of required tickets | Existing lease-loss handling before further dispatch | Let a detached receipt authorize business entry |
| Detached quarantine with incomplete or foreign proof | Keep unresolved and preserve the existing diagnostic or failure path | Convert absence directly to release |
| Quarantine with verified matching committed release | Eligible owner can publish the original winner, retaining evidence | Copy a losing caller ID or release the successor |
| Provider accepted, live owner still busy | Preserve accepted response and pending repair under the existing evidence requirements | Require the caller to create a second confirmation |

Review every phase, including unknown persisted values. Cover token, ticket group, generation, winning identity, holder, pending marker and intervening owner. Compare the general policy against the existing six allowed publication edges out of 24 combinations. Preserve the distinction between a publication attempt and a persisted phase.

## Outbox attempts

[OutboxStoreRules](../../../../src/OrcaCore.Provider.Abstractions/OutboxStoreRules.cs) already classifies claimability. Settlement also depends on [recovery rules](../../../../src/OrcaCore.Provider.Abstractions/RecoveryRules.cs), record kind and a current attempt. Compare [InMemory](../../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs) and [SQL Server](../../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStateEngine.cs) CurrentClaim with [PostgreSQL](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs) SettleOutboxAsync and its publication path. Claimability alone cannot prove a right to settle.

| Facts | Expected behavior | Negative control |
|---|---|---|
| Current, live, eligible claim released explicitly | Make retryable using release semantics | Count an external delivery failure |
| Attempt superseded while the old caller waited | Reject old mark, release or poison and preserve winner | Compare record ID only |
| Matching attempt expires while waiting for the row lock | Reject settlement and retain required expiry retirement so rollback of the clock cannot revive it | Sample time before the wait |
| Typed external publication lacks entry proof | Preserve the existing worker materialization-failure exception and reject unauthorized settlement | Permit arbitrary pre-entry success |
| A newer DAG notice replaces a claimed one | Preserve attempt history and reject old acknowledgements before and after reclaim | Clear the attempt counter |

For each matrix row record the operation, validated facts, expected decision, existing caller result, allowed bookkeeping, forbidden effects, committed evidence, and test that fails on the wrong edge. Derive expectations from the paired contracts and reviewed schedules. Generating the oracle from the production switch would verify only self-consistency.
