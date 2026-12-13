# PostgreSQL operations for OrcaCore 1.0.0-rc.1

## Reference load and fenced restore

Two independently initialized repetitions passed using the private RC1 archives from source
`98036f1c81338b7f85e3dc75ba39b5059e559a67`. The runner verified all twelve package
archives, then checked the nine restored OrcaCore dependencies against the candidate
feed checksums in a fresh cache. Each repetition ran two .NET 10.0.14 JIT worker
processes on Windows 11 Pro x64 and a dedicated PostgreSQL 17.10 Linux container
bound to a loopback port. Each container had a four-CPU quota, 2 GiB of memory,
100 maximum connections and 128 MB of shared buffers, with `fsync` and
`synchronous_commit` enabled. [Sanitized observations and provenance](postgresql-pilot.jsonl)

| Repetition | Timed runs | Load window | Runs/s | DAG p95 | Ordinary p95 | Dump | Restore to drain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 48 | 33.07 s | 1.451 | 7.948 s | 2.992 s | 0.422 s | 6.295 s |
| 2 | 48 | 33.06 s | 1.452 | 7.946 s | 3.041 s | 0.403 s | 6.255 s |

Both repetitions passed the [reference thresholds](../../v1-acceptance-checklist.md#reference-postgresql-workload-and-exit-thresholds).
Each retained 24 warm-up runs with 456 committed workflow events and 72 DAG
events. Each accepted 48 timed releases and reported 48 duplicate dispositions.
Remote output waits made 73 and 72 projection reads respectively. Each repetition
observed up to six observer registrations, two reserved units and a sampled outbox
backlog of 30. Both drained to 76 expected sink effects with zero extra effects,
observer denials, over-reservation, governance retry exhaustion reports, poisoned
outbox items, queued requests, outstanding leases, or external outbox backlog.

After workers stopped, the pilot restored a fenced schema dump into a separate
empty database on the same PostgreSQL service. The restored workers resumed the
two held children under their original tickets and granted the queued successor
a distinct ticket. The source-only ingress probe demonstrated the backup cutoff.
Pre-cut ingress remained deduplicated, and the surviving sink received the same
publication ID and payload with one additional attempt and one durable effect.
Restore-to-drain includes the archive restore, identity checks, replacement worker
startup, ingress, and drain. The results apply to this workload and machine.
Managed failover, point-in-time recovery, live-writer backup, and sink restore
require separate qualification.

## Repeated worker loss

The [RC1 worker-loss runner](../../../eng/qualification/Invoke-Rc1WorkerLoss.ps1) restored nine application packages from the same verified feed and reused the [existing two-worker scenario](../../../eng/qualification/PostgreSqlPreview4/Program.cs). All 20 sequential trials passed over 463.521 seconds on one PostgreSQL 17.10 container with a fresh schema per trial. Each trial stopped the original worker during contention, checked that the surviving worker retained the wait and ticket, then exercised another handoff to a replacement. All trials ended with zero reserved units, queued requests and outstanding leases. The [trial summaries](worker-loss.jsonl) include elapsed time and log hashes.

To repeat the runs, set `$feed` to the extracted package directory and choose a new evidence directory. The recorded image ID is local to the Docker host. On another host supply the PostgreSQL 17.10 image available there and record its ID.

```powershell
$source = '98036f1c81338b7f85e3dc75ba39b5059e559a67'
$image = 'sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4'
./eng/qualification/PostgreSqlV1/Invoke-Pilot.ps1 -Version 1.0.0-rc.1 -SourceCommit $source -PackageDirectory $feed -PostgreSqlImage $image
$results = Join-Path ([IO.Path]::GetTempPath()) ("worker-loss-" + [guid]::NewGuid())
./eng/qualification/Invoke-Rc1WorkerLoss.ps1 -PackageDirectory $feed -EvidenceDirectory $results -Image $image -Repetitions 20
```

The campaign measures repeated handoffs across fresh processes. Long-lived process memory growth, multi-day traffic, managed failover and platform-specific production throughput remain unmeasured.

## Operational fault checks

At the candidate source, 36 selected engine, host and in-memory certification
tests exercised telemetry, poison handling, durable recovery and resource
ownership. Another 30 passed in the lease, companion and management selection.
The counts describe test executions and can overlap. Explicit host scenarios
are excluded from those totals.

The [protected-work scenarios](../../../tests/OrcaCore.Hosting.Tests/ProtectedStepLeaseRecoveryTests.cs)
ran separately with explicit selection. All eight PostgreSQL and eight SQL Server
cases passed. Each crossed late work with grant or retry wakeups. The cases
cover a confirmed stop, a fenced owner and an empty lookup. An empty lookup
alone cannot prove physical settlement. The servers used disposable Linux
containers. The SQL Server results retain the experimental support tier.

## Operator walkthrough

1. **Prepare the deployment.** Record the package checksums, workflow and DAG definition versions, PostgreSQL version, schema, governance partition, and external dispatch destinations. Start RC1 with a fresh schema. Use host-managed secret storage and authenticated operator endpoints. Review grants separately for worker, ingress, backup, restore, and maintenance identities. Verify that each identity can perform its required operations with the intended schema and that it cannot act outside its deployment boundary. The local pilot uses a disposable database administrator credential. [Production readiness and security guidance](../../production-readiness.md#security-checklist) · [Cold cutover procedure](../../v1-acceptance-checklist.md#initial-postgresql-cutover-policy)
2. **Recover a lost worker.** Record the run, child, wait, lease ticket, protection token, and external operation identity from authoritative state. Start a replacement worker with the same packages and definitions against the same schema. Verify that it resumes the committed occurrence and check that queued successors advance only after the existing obligation resolves. The external executor should create or observe the same operation by operation ID. A lost process leaves the external executor's state unknown until the executor supplies authoritative evidence. [Worker process loss rehearsal](../../../eng/qualification/PostgreSqlPreview4/lease-handoff-follow-up-2026-12-06.md)
3. **Investigate poison.** Inspect the queue lane, record ID, dispatch attempt, diagnostic code and detail, and committed runtime position. For definition-binding issues, verify package and definition availability on the worker. For poisoned delivery, reconcile the event ID with the sink before deciding on host-owned remediation. Preserve the original evidence and deduplication identity. Continuation poison calls for advanced operational recovery. The ordinary application surface has no poison rearm. [Continuation poison contract](../../specs/16-requirements-durable-driver.md#dr-036-poison-and-stuck-handling) · [Outbox attempt fencing](../../durable-driver-lane-host.md)
4. **Resolve a quarantined lease.** Inspect the exact obligation through `IDurableResourceLeaseDiagnostics`. Treat its units as reserved while the work could still be active. Require authoritative stop or fencing evidence for the exact external identity and protection token. In the Kubernetes companion, match the original Job UID, verify terminal status, and verify that owned or token-labelled Pods have stopped. A stop request acknowledgement or elapsed review interval leaves the obligation reserved. After host authorization, submit the token and a stable confirmation ID through `IDurableResourceLeaseRecovery.ConfirmProtectedWorkStoppedAsync`. Verify the recorded disposition and the successor's distinct ticket. [Companion stop-proof rehearsal](../../../eng/qualification/KubernetesCompanion/README.md)
5. **Observe pressure and drain.** Export the host's operational snapshots with authorized, redacted access. Check queued requests, reserved and quarantined units, quarantine age, outbox counts by lane and state, and late physical bodies. Inspect the expected sink effects by event ID and payload. A zero in-flight backlog should coincide with zero outstanding leases and the expected committed effects before declaring the release rehearsal drained. [Metric names and collection behavior](../../observability/resource-governance-dashboard.md)
6. **Restore at a fenced cut.** Stop admission, stop and fence source writers, and retain a logical backup along with its cut time and package, schema, and definition identities. Restore into an empty destination and validate retained keys, waits, run and child IDs, tickets, and pending dispatches before starting the destination workers. Reconcile any admissions and effects after the backup boundary before reopening ingress. Keep the destination stopped if the interval cannot be reconciled. An idempotent surviving sink should record one effect when the same publication is redelivered after restore. [Fenced restore contract and workload](../../../eng/qualification/PostgreSqlV1/README.md)
7. **Authorize destructive changes explicitly.** Verify the target deployment, requested scope, and expected effect before passing the API's explicit destructive confirmation for termination. The host must authenticate and authorize the operator and retain an audit record. Termination fences workflow progression. Use the protected-work stop procedure when physical work might still hold capacity. Run retention or purge through authorized provider maintenance, which protects active instances and live inbox and outbox references. [Management contract](../../specs/09-requirements-management-operations.md) · [Provider maintenance boundaries](../../observability/resource-governance-dashboard.md)

The RC1 pilot exercises loss of the source workers at a fenced backup cut, replacement workers, retained leases, queued capacity, ingress deduplication, and outbox redelivery. The poison, quarantine, stop-proof, access, telemetry-export, and destructive-action procedures above are a source walkthrough. The previously recorded Kubernetes probe supplies separate local evidence for quarantine and stop-proof behavior. Deployment-specific authentication, database grants, secret rotation, and alert delivery require qualification in the intended host environment.
