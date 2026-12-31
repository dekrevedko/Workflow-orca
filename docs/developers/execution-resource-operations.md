# Operating execution resource limits

Use the [application guide](execution-resources.md) to identify which
scope and policy apply. Record the store and incarnation, partition,
exact resource and class, workflow definition and version, instance,
attempt, dispatch and business operation ID. Keep raw IDs in access-controlled
incident records. Exclude credentials and private inputs from logs.

## First checks

1. Count queued occurrences, active bodies, confirmed starts and external
   receipts separately. Compare the oldest eligible wait with healthy
   recovery intervals. A rate limit can leave a free slot idle.
2. Inspect `orca.execution_resource.policy_decisions` by outcome.
   Durable also reports `orca.execution_resource.waiting_classes` and
   `orca.execution_resource.next_check` in seconds for the next check.
   These measurements describe observations. Never use them as ownership
   or settlement proof.
3. Check that compatible workers still poll the store. Compare a small
   independent workflow with the blocked key. If both stall, inspect
   provider connectivity, command timeouts, worker occupancy, scheduler
   health and database blocking before changing any limit.
4. If loss of authority could result in duplicate external work, stop
   new submissions for that dependency while reconciling by business ID.
   Preserve the provider state, physical observations and business ledger
   for the incident. Do not clear admission or lease rows manually.

## Symptoms and actions

| Symptom | Action | Check before returning traffic |
| --- | --- | --- |
| Hot key and healthy unrelated work | Inspect start-window expiry, class demand and physical service time. Reduce intake. Split long unrelated steps on a new definition version. | Oldest eligible age falls and other classes still progress. |
| Host fails registration | Compare exact spelling and case, scope, enabled constraints, class names, rate mode, version and digest. Check for a legacy throttle or unsupported provider. Restore a compatible binary and configuration. | Preflight the complete definition set and confirm parked work resumes. Never weaken a distributed rule to local mode as a fallback. |
| Store route lost or renewal uncertain | Stop routing new work to the isolated host. Restore network and database access. Preserve the execution-linked renewal history. Recovery uses the store's decision and ownership evidence. | No stale publication, no unexplained extra receipt, all affected occurrences resolved or explicitly held. |
| Local confirmation is uncertain | Inspect `local_confirmation_uncertain` and `local_confirmation_abandoned`. Recover the original store and allow reconciliation. A caller cancellation cannot prove a failed append. | A rejection releases the tentative reservation. A confirmed start remains charged for a full window from observation. |
| Lost wake or growing parked queue | Check continuation selection, due discovery, capability filtering, provider indexes and `local_wake_uncertain`. Restore normal polling even if another signal arrives. | The exact waiter resumes once or is removed by its winning control. Look for stranded eligible siblings. |
| Exceptions in a custom policy | Check `fault` on Ephemeral or `local_policy_fault` on Durable. Restore a compatible deterministic rule. Keep external calls outside evaluation. | Re-evaluation succeeds and faulted decisions incurred no start charge. |
| Clock shifts or disagreement | Compare database UTC to a trusted clock and inspect failover time. Pause affected work if early expiry could cause harm. A forward jump can shorten apparent ownership and a backward jump can extend waits. Repair clock synchronization. | Reconcile grants and rolling-window history before resuming. Never rewrite original start times to compensate. |

## A step is still running after a timeout

A local host keeps capacity until physical return. Investigate the downstream
call and cancel it through its supported control path. Restarting the host
resets local accounting and cannot prove an external operation stopped.

A distributed grant follows execution activity. Once a stop becomes
irreversible, later activity cannot extend that grant. Return can release it
earlier. Otherwise a replacement may proceed after the frozen horizon even
if the previous process can still write. A responsive operation that has
no irreversible stop may keep its slot. Set realistic downstream timeouts
and workflow deadlines. If any overlap is unacceptable, use protected
execution and a verifiable integration.

## Reconcile protected work

Use `IDurableResourcePoolManagement` for counts and
`IDurableResourceLeaseDiagnostics` for the exact outstanding obligation and
tickets. Record the original token, job incarnation, occurrence, dispatch
correlation, issuer and evidence references. A worker crash, missing response,
timeout or absent receipt alone cannot establish settlement.

Verify the original external operation through an authenticated outcome
source. If any effect remains uncertain, keep the obligation quarantined
and escalate to its operator. When every protected effect is proven stopped,
a trusted recovery client can call
`IDurableResourceLeaseRecovery.ConfirmProtectedWorkStoppedAsync` using the
original token and one stable confirmation ID. Retry an ambiguous response
with the same ID. Investigate a conflict, unknown token or non-confirmable
state against the stored history. Never generate new IDs to force a result.
Read back the accepted confirmation, released tickets and successor progress.
The [Render consumer](../../eng/qualification/ExecutionResources/Render/Program.cs)
demonstrates both verified rejection and explicit stop confirmation.

## Drain, replacement and rollback

Disable new intake first. Keep eligible workers available to drain accepted
jobs. Reconcile terminal states and business outputs, live and parked
occurrences, pending outbox deliveries, timers and recovery records.
Distinguish a future deadline timer from stranded runnable work. Preserve
protected obligations independently of ordinary counters.

Before changing binaries, retain a consistent backup and record the package
hashes, store version, compatible worker definitions and policy catalog.
Rehearse restore in isolation. Fence old writers before switching traffic.
Verify the restored incarnation, dispatch receipts, grant and start history,
waiting occurrences and protected ticket sets. Use only binaries compatible
with the persisted state. A predecessor that cannot interpret ordinary
admission must never resume a live catalog. Restore a verified compatible
deployment or repair forward. A rollback rehearsal and independent evidence
review are required before release promotion.
