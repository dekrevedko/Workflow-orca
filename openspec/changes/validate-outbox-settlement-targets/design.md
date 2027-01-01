## Context

[Proposal](proposal.md) · [Observed results](artifacts/investigation.md) · [Proposed amendments](artifacts/contracts.md)

The provider port represents both storage state and a caller's requested outcome with `OutboxRecordState`. A live handle proves that a worker has a claim. It does not establish that the requested destination is meaningful. [PR-012](../../../docs/specs/10-provider-model-and-extensibility.md#pr-012-outbox-store-port) names the three outcomes. The implementations disagree on how to enforce them.

## Goals / Non-Goals

Make every provider enforce the same permitted requests, preserve existing evidence and support diagnosis of stranded records. Keep the public signature, persisted values, current transaction ownership and normal pump behavior. Exclude automatic replay, changes to claim selection, a generalized lifecycle evaluator and other lease or workflow refactors.

## Decisions

### 1. Separate outcome permission from authority

Use one internal, allocation-free positive list in the existing [OutboxStoreRules](../../../src/OrcaCore.Provider.Abstractions/OutboxStoreRules.cs). It operates on the requested value alone. A future enum member is refused until its settlement semantics are deliberately adopted. An enum membership test would still accept Pending and Claimed. Changing the public method to take an outcome enum would break provider implementations and still require range checking.

| Requested operation | Effect on an otherwise eligible live attempt |
|---|---|
| Mark Dispatched | Consume the handle once and record success |
| Mark Retryable | Apply current failure handling, including terminal poison at the publication limit |
| Mark Poisoned | Apply the existing permanent failure path |
| Mark Pending, Claimed, or an unknown value | Return false, leave the live attempt usable and change no record or failure evidence |
| Release | Use the existing conditional release without charging a dispatch failure |
| MarkPoisoned with detail | Preserve immutable poison evidence and the separately authorized materialization path |

A typed publication still needs the matching send entry for an ordinary mark. An invalid mark neither enters a send nor uses the materialization exception. Preserve worker capability and incarnation checks, destination restrictions, cancellation, stale-attempt refusal and operation-specific exceptions.

Preserve [PR-087](../../../docs/specs/10-provider-model-and-extensibility.md#pr-087-work-claims-preserve-each-lanes-duration-and-batch) and [RecoveryRules.CanSettle](../../../src/OrcaCore.Provider.Abstractions/RecoveryRules.cs). A direct generation-zero mark that already qualifies needs no new ambient worker grant. Validate the store incarnation whenever a grant is supplied. For redrive (generation above zero), require the current generation's positive live attempt and a grant for the correct incarnation, pinned destination and writer key. An earlier attempt cannot settle a new generation. Apply the existing typed entry rules independently at either generation.

### 2. Check inside the existing settlement boundary

InMemory and SQL Server evaluate the target after the current claim check under the same lock or transaction and before the event branch or ordinary assignment. Retain the check for typed entry independently. Align the [test store](../../../tests/OrcaCore.TestSupport/Providers/FakeWorkflowEventStore.cs) for the applicable target rule. Do not grant permission in a wrapper or add a preliminary store read.

For PostgreSQL use the same permission in both publication settlement and the locked ordinary update. For ordinary rows bind the permission into the conditional update. A live invalid request must update zero rows. An authorized expired request must still retire its lease and report false. Sample time after acquiring the row lock. Derive the result from the applied disposition, never from the mere presence of the row. Keep existing transaction ordering, predicates and parameterized values. No added round trip or second settlement.

For both databases, acquire the conflicting lock in a separate transaction, start settlement on a live claim, establish that the session is blocked, and wait for the database clock to cross the lease deadline before releasing it. Test valid and invalid requested outcomes on separate claims. Keep the test clock unset through retirement. PostgreSQL binds its test timestamp before the ordinary update waits. Only inject rollback after retirement commits, then verify that the old handle cannot settle and a new claim can progress.

An early return at the port would skip incumbent validation and could prevent permanent retirement of an expired attempt. Returning false can therefore coexist with the **existing** expiry bookkeeping. After clock rollback a retired attempt must remain invalid. Expiry handling may differ in physical representation across stores. No invalid request may consume a live attempt, overwrite its metadata, promote another owner, increment failures or create a dead letter.

### 3. Keep provider validation independent of scheduling

A refusal conveys no permission to invoke the adapter again. A caller still holding a current claim can submit the correct outcome or use the release operation. A lost successful reply cannot authorize a second settlement of the same handle. Preserve worker fairness, continuation grouping, DAG wake replacement and at-least-once dispatch. Exercise each via an independent expected-result matrix. The later lifecycle work may reuse this predicate once it passes the same tests.

### 4. Preserve unknown rows during maintenance

The [instance maintenance port](../../../src/OrcaCore.Provider.Abstractions/WorkflowProviderMaintenance.cs) has no dedicated unknown-state blocker. Reuse PendingOutboxDispatch solely as a cleanup blocker for unresolved dispatch evidence. Inspection reports the blocker and archive and purge return Rejected when it is the deciding blocker. Keep higher-priority blockers intact. Never change the stored state to Pending, count a new failure or infer a successful send. The separate read-only inventory reports the raw state. Re-evaluate in the mutation boundary even if earlier inspection allowed cleanup. Check the authoritative data before filtering resolved poison or deleting any related data. Preserve a decoding failure as an integrity error without committing destructive changes.

Check [InMemory](../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs), [SQL Server](../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStateEngine.cs) and [PostgreSQL retention](../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.Retention.cs). Today numeric unknowns escape the enumerated blockers and can be removed in the instance-wide delete. PostgreSQL must compare exact persisted names, since enum parsing also accepts numeric text. An invalid raw token that aliases a valid enum must never count as positive proof of a cleanup-safe state.

For [InMemory observer cleanup](../../../src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.Dag.cs), SQL Server's state engine and [SQL-backed observer cleanup](../../../src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunSqlStore.cs), inspect the entire addressed notice group under the existing lock. Match run, subscription and boot recipient. If any state is unknown, keep the group and subscription together. Do not delete healthy siblings of the affected coordinate or count a removal. Unsubscribe can still expire the subscription. Retention alone cannot renew the lease or consume live admission capacity. Apply the same guard to explicit unsubscribe and periodic expiry pruning.

Treat unknown state as protected evidence under the existing [bounded pruning rule](../../../openspec/specs/durable-persistence-and-outbox/spec.md#requirement-outbox-delivery-is-adapter-driven-and-at-least-once). Continue scanning past retained groups within the existing page budget and wrap the cursor. The bound continues to apply to unrelated eligible rows and applies to the protected coordinate once reconciliation removes the blocker. Preserve live claims, poison history, uncertain admissions, child work and unaddressed progression. Retaining one coordinate must not freeze the entire run.

## Risks / Trade-offs

- Some direct store callers may rely on assigning Pending or keeping Claimed alive. Document the behavioral correction and identify those callers before rollout. Use the supported release operation for relinquishment.
- A retryable request may produce poison under the current limit. Compare the request, actual result, durable state and failure history separately.
- A legacy undefined value cannot prove delivery or non-delivery. Preserve that uncertainty. Never classify a record by casting it to an enum and accepting any parsed integer.

## Migration Plan

1. Reconcile against merged lease and Stage 2 branches. Check existing data on a read-only snapshot with the provider-specific inventory described below, keep backups and identify direct writers. Pause affected writers for remediation under the existing deployment policy.
2. Include a documented read-only diagnostic for InMemory backing data and both database formats. Examine the authoritative state and any indexed projection. Report record key, kind, attempt, raw state, relevant generation and discrepancy without exposing payloads. Do not infer corruption from a legitimate Pending or Claimed value alone. Test undefined numeric states and unreadable persisted values in isolated copies.
3. Preserve the original record and associated proof. Isolate affected work and require operator reconciliation with the authoritative workflow, sink or deduplication evidence. A separately reviewed repair or restore must identify the exact row and generation, preserve identity and prevent conflicting writers. With insufficient proof leave the row untouched and escalate. This proposal adds no repair writer or permission to resend.
4. Deploy the validated provider set together under existing compatibility rules. On rollback drain writers and retain the inventory and backups. Reverting to older code reopens the invalid-write path. Keep direct settlement writers stopped until the guard is restored. No schema rewrite or automatic data reset is required.

## Open Questions

No policy decision blocks proposal review. Production prevalence and safe disposition of any individual historical row require deployment-specific evidence.
