# Operating a workflow with a single execution owner

This is the implementation runbook for the [change](../proposal.md). It does not authorize a release or an in-place migration. PostgreSQL is the primary durable qualification target. SQL Server remains experimental. InMemory tests share one provider object and make no claim about process survival.

## What a caller can rely on

Each instance has one logical decision maker. Work can move between thread-pool threads. Different instances, including durable children of one DAG, can advance concurrently. A durable run scheduler still has its own run fence. A step may be running outside the reader when a control wins or when a different host gains authority. Only a decision under the current grant can change the workflow.

Use an idempotent start key and retain the returned instance identity. Retry ambiguous event acceptance with the same event ID and envelope. Query the durable outcome after a lost reply. Cancelling a caller's wait does not request cancellation of the workflow. A workflow cancellation request is distinct from termination. Pending cancellation can still time out at the workflow deadline. Wait for physical settlement when the API exposes it. A terminal snapshot alone is insufficient evidence that a blocked body or an external effect has stopped.

Do not await an ordinary message back to the same instance from its own current invocation. In particular the ephemeral event router rejects that cycle. Return from the body, publish through an appropriate boundary or use a different instance. Never keep using an invocation's mutable state after return. Await work that is part of that invocation and pass the supplied token through cooperative calls.

A crash after authorization can produce zero physical entries. A crash after an external submission can leave the effect unknown. Use stable business idempotency keys and a downstream fence or read-back where available. A new epoch, an empty external lookup or a missing heartbeat cannot establish that a protected operation stopped. Keep its capacity reserved until the exact return or trusted evidence and resource reconciliation allow release. An operator confirmation must identify the exact holder, protection token and generation. Do not mark work stopped just to unblock a queue.

## Multi-host behavior

Each runtime boot gets a new identity. All workers, callbacks and maintenance clients for a cohort must address the same store and schema, matching governance partition, operation definitions and protocol. Register each required workflow version on a worker. An ingress-only host may accept a matching event against an existing binding. An unbound full host must preserve a wake until a compatible worker can advance it.

The authority row records the store incarnation, workflow identity, epoch, current grant and revision, control, monotonic time floor, activity evidence and next recovery time. The provider samples time while serialized. Claim attempts for timers and deliveries have their own identities. A five-minute delivery lease held by a dead pump must not suppress the separate recovery scan. Recovery and normal continuation processing share the configured continuation worker limit. Neither may acknowledge the other's delivery attempt.

| Signal | Interpretation | Operator check |
|---|---|---|
| Busy or superseded grant | A different owner can still commit | Compare epoch, boot and the committed stream position. Do not clear the row. |
| Due recovery time | Expired owner, runnable continuation, retry, control or cleanup | Verify worker health, registration, partition and claim age. Check the next sweep and inspect poison or retry history. |
| Pending control | Durable registration or cancellation awaiting the next decision | Check physical activity and the workflow deadline separately. Escalate through the supported management API only. |
| Terminal with retained ticket | Reconciliation or trusted stop evidence is still needed | Inspect the resource obligations and audit trail before admitting a successor. |
| Authority inventory or digest mismatch | Incompatible writer, store or restore | Stop admission. Verify the exact package manifest, schema and isolated backup. |

Initial timing parameters live in [document 11](../../../../docs/specs/11-non-functional-requirements.md). The grant and activity windows are 30 seconds. A progress-aware grant renewal runs every ten seconds. A body supervisor checks activity and control at one-second intervals. An unacknowledged control can be retaken after five seconds. The recovery loop checks indexed due rows every five seconds with a rotating cursor. Database contention, unavailable hosts, missing definitions and physical cleanup can add delay. These are scheduling parameters, not service-level guarantees.

Use existing provider health, outbox and resource diagnostics first. A read-only operator on PostgreSQL can inspect the following fields in the verified cohort's schema. Never log the full payload or a customer envelope.

```sql
select instance_id, recover_at,
       payload::jsonb ->> 'Epoch' as epoch,
       payload::jsonb ->> 'ControlRevision' as control_revision,
       payload::jsonb ->> 'DrivePending' as drive_pending,
       payload::jsonb ->> 'CleanupPending' as cleanup_pending
from orcacore_instance_authority
where recover_at is not null and recover_at <= clock_timestamp()
order by recover_at, instance_id
limit 50;
```

## Cutover, recovery and rollback

1. Pin the old executable set, package checksums, schema digest, partition and registration inventory. Stop new starts and external ingress. Drain existing workflow and DAG work, retries, outboxes, timers and leases. Inventory unsettled work and reconcile ambiguous effects. An incomplete stop is a reason to keep the old cohort isolated.
2. Fence old writers at the deployment and database boundary. Include callback endpoints, timer workers, maintenance jobs and tools. Verify that old identities cannot connect to the new store. Preserve a recoverable backup and the original binaries. The migration scripts target fresh schemas. Never edit the digest or add authority tables by hand to an old store.
3. Install the matching cohort in a fresh schema. Verify exactly one protocol-1 execution store row, a unique incarnation, the authority table and its recovery index. Use a rehearsal start, direct callback, cancellation, failover and replay with representative versions before admitting new traffic. Do not share this schema with an older writer.
4. For disaster recovery, stop and exclude writers on both sides. Restore into an isolated target with no inherited application privileges. Compare inventories, durable bindings, protected obligations, outbox identities, schema owners and exact binary compatibility. Rotate the store identity and authority references together while offline. Clear live grants, preserve epochs, time floors, deadlines, control and original physical evidence, and make unresolved nonterminal or cleanup work discoverable. Never translate an old supervisor's receipts into the new incarnation. A protected unresolved old dispatch remains quarantined.
5. The [PostgreSQL drill](../../../../eng/qualification/Invoke-Rc1WorkerLoss.ps1) with `-OperatorDrill` invokes [the isolated rotation check](../../../../eng/qualification/Rc1Operator/RotateRestoredAuthority.sql) inside its own disposable database. It checks writer exclusion and a preserved poison record. Its role names and target are deliberately specific to the drill. A production disaster recovery procedure still needs privileged review, external reconciliation and a restore-to-service exercise. There is no qualified SQL Server rotation procedure in this change.
6. Admit only one reconciled cohort. Prior to new acceptance a rollback may restore the original isolated deployment. After new admissions, drain and reconcile the new cohort before changing direction. Reverting binaries against the new schema, starting both copies or replaying external submissions blindly can duplicate work.

## Rehearsal on December 19, 2026

The [reproducible drill](../../../../eng/qualification/InstanceOwnership/Invoke-OwnershipProbe.ps1) ran against the ownership code at `c2ee4409` and PostgreSQL 17.10. It creates disposable databases and three independent role credentials. No live store is accepted as input.

```powershell
./eng/qualification/InstanceOwnership/Invoke-OwnershipProbe.ps1 -Scenario Restore -EvidenceDirectory "$env:TEMP/orca-restore-$([guid]::NewGuid())"
```

One active body finished once. A second workflow kept its original wait. The source drained in 281 ms with no live grants or reservations. The probe revoked access and verified zero sessions, restored access only to the source, restarted the old host, read the result and original wait, then drained and excluded it again. This tests rollback **before** admitting successor work. The database identities in [the recorded results](ownership-probes.json) differ after offline rotation. A fresh host read the completed binding without another body, delivered a direct event to the preserved wait and completed a new start. Both cross-database connection attempts were denied. Independent review is recorded in [the review log](final-reviews.md). The separately packaged poison-record operator drill and worker-loss runs exercise different recovery paths.

The rehearsal is a same-protocol restore. For upgrades from an incompatible store, use the fresh-store procedure above. No production rollback after accepting new work, SQL Server restore automation, open external job reconciliation or deployment approval follows from this test.

The implementation stores physical history with the authority row. Watch row size, renewal traffic, transaction latency, recovery backlog and queue fairness on long histories. No production capacity limit or retention policy for those histories is established by the bounded checks.
