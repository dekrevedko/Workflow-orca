# Contract amendment and verification plan

The implementation base is merge `271d53b0`. It combines the reviewed proposal `0dce4471`
and PR #74 head `8c2cd992`. Since design base `4224315b`, only the D06 poison probe
and the ephemeral long-delay qualification inventory changed. Preserve both checks.
The current review covers all amended numbered requirements and the complete live
canonical delta, including the narrower predecessor timeout rule.

## Ownership inventory

| Entry or writer | Serialization and recovery obligation |
|---|---|
| EphemeralWorkflowFacade, InMemoryInstanceRegistry, EphemeralWorkflowEventRouter, EphemeralDefinitionRuntime | Provisional starts and replay share binding admission. Route lock precedes owner enqueue. Preserve caller cancellation and accepted receipts. |
| InstanceLane, InstanceExecutionLane, InMemoryExecutionStateAdapter, SuspensionScheduler | One reader per instance. Select, authorize and accept only one unfenced body. Retain independent control, deadline and return work through shutdown and retirement. |
| DurableStartService, DurableWorkflowEventIngressCore, DurableInboxContinuationPump | Commit acceptance and routes under binding and route keys. Submit matches, callback-only work and child starts to eligible owners. |
| DurableWorkflowFacade, DurableWorkflowDriver, DurableContinuationPump, DurableFiberDriverExecutor | Acquire before entering the interpreter. Revalidate controls before selection, dispatch and settlement. Busy is a deferral. Reconcile exact outcomes on lost replies. |
| DurableWorkflowRuntime, DurableCommandProcessor, DurableCommitPipeline and store appenders | Persist control intent independently. Condition all owner writes, including checkpoint, inbox match, rollover, park, rearm and notices, on the same authority transaction. |
| OrcaCoreTimerHostedService, DurableOutboxPump, WorkflowEventOutboxPump, continuation and application claim paths | Validate an exact claim including same-worker reclaim. Reject legacy writes. Preserve the last wake through interrupted batches. |
| DurableResourceLeaseRecovery, DurableScopedReservationRecovery, SerializedResourceGovernanceAggregate and provider governance stores | Use the lock order in document 10, including trusted resize, promotion, cancellation, release, renewal, review and confirmation. Keep tickets quarantined on uncertainty. |
| Operational sweeps, worker replacement, restore, retention and schema setup | Use indexed discovery and exact identities. Never reset epochs, reclaim by age or admit incompatible writers. Separate workflow, DAG and physical activity. |

## Review and test checkpoints

Use the internal budgets in document 11 as initial qualification settings. Delayed time
observations and expired authorities must not revive activity. For protected work accept
an authenticated exact return, independently confirmed process exit or a resource fence
excluding stale action. Retain all ambiguous external obligations until trusted disposition.

| Slice | Baseline or negative control | Required observation |
|---|---|---|
| Shared decision, ephemeral | Remove the cancellation priority or seal the last deadline wake. Baseline LifecycleMachine cannot time out pending cancellation. | AC-647/649 and the capacity schedule of AC-653 in both modes, retained physical pins, throwing item Return, independent unrelated keys and native consumer. |
| Durable owner and providers | Exercise two boots, then isolate epoch by same-boot reacquisition at equal version with every other predicate live. Remove only the epoch comparison. Separately roll time backwards after expiry rejection. D06 previously admitted either append. | AC-648/650 and AC-653 restart and skew on real stores, exact return and rejected substitution, stale protected and unfenced claim operations. |
| Governance and delivery | Omit B's entire control gate (revision and pending intent) in a cold multi-pool promotion. Drop a successor wake on handoff. | AC-651 with both orders, no stranded accepted work, no bypass by maintenance. |
| Combined | Compare workload and process-death schedules with #76–#79 and the [issue map](../../../../docs/releases/1.0.0-rc.2/claims/architecture-review.md). | AC-652, separate live rollback and late submission, original D06 controls, old and new release inventories and measured load. |

Independent contract approval precedes engine edits. Each source slice records its own
baseline or negative control, test outcome and review target. Passing a model or a subset
of integration tests does not authorize rollout.

For every negative control require the specific forbidden write or lost wake under mutation and its rejection or preservation with the intact guard. A different failure does not count.
