# OrcaCore 1.0 acceptance checklist

Status: GUIDE. The optimized `1.0.0-rc.1` is published as a prerelease. Stable 1.0.0 remains pending; deployment qualification and any stable publication require their own decisions. Record the exact source, package hashes, environment, results and owner decision at each exit. Historical checklist entries retain their original candidate identities.
[Support and measured limits](production-readiness.md) ·
[RC1 release evidence](releases/1.0.0-rc.1/README.md)

## Support and compatibility

### Support target

The [RC1 decision](releases/1.0.0-rc.1/compatibility.md) fixes the support
scope and public contract for qualification. Platform claims remain subject to
the deployment evidence below. The [verification map](releases/1.0.0-rc.1/verification.md)
distinguishes source tests from package checks. Follow the
[operator walkthrough](releases/1.0.0-rc.1/operations.md) for recovery drills.

| Surface | 1.0 target |
| --- | --- |
| Ephemeral | .NET 10 x64 on Windows Server 2025 and Ubuntu 24.04. Full trimming and Native AOT apply to the documented [ephemeral recipe](ephemeral-native-support.md). |
| Durable and typed DAG | .NET 10 x64 JIT on Windows Server 2025 and Ubuntu 24.04 with PostgreSQL 17. The reference load rehearsal uses PostgreSQL 17.10. Qualify the deployment platforms and the exact release packages before approving the support claim. |
| Other providers | In-memory for development and tests. SQL Server remains experimental with correctness and restart coverage. |
| Companion | The published core packages keep the integration boundary. The optional Kubernetes companion has local cluster evidence. EKS and managed-failover deployment qualify separately before any support claim. |
| Persistence | Use fresh 1.0 schemas and same-version backup/restore for initial support. A preview-store migration, mixed-version live writers, and a different-version rollback require an explicitly qualified path. |

- [x] Approve the 1.0 support matrix. Start with .NET 10, ephemeral execution, and
  PostgreSQL-backed durable workflows and typed DAGs. Qualify PostgreSQL 17 first
  and name the host and database versions that receive support. Publish the
  development/test in-memory role and experimental SQL Server tier explicitly.
  Declare the bounded native ephemeral profiles and any companion deployment
  included in the release claim.
- [x] Freeze the application API, diagnostic and exception codes, and the
  separately versioned advanced provider contract. Document changes that require
  a new workflow or DAG definition version and how 1.x deprecations will be
  handled. Compare the candidate's compiled public surface and package graph
  against the approved declarations.
  [RC1 package and compiled API comparison](releases/1.0.0-rc.1/README.md)
- [x] Select a fresh PostgreSQL schema for 1.0. Use same-version backup and
  restore with the recorded packages and workflow and DAG definitions. Preview
  state migration, mixed-version writers and cross-version restore require
  separate qualification.
- [x] Rehearse the PostgreSQL cold cutover from published preview.4 to private
  candidate 1.0.0-rc.p06. The receipt records writer fencing, incompatible
  bindings, pre-admission rollback and drained same-version restore.
  [P06 qualification](../verification/tla/provider-fault-coverage/P06-qualification.json)

### Initial PostgreSQL cutover policy

1. Stop preview ingress, drain and reconcile admitted work, and stop and fence
   every preview writer, including background workers and operator tooling.
   Retain a backup of the fenced preview store with its package and definition
   identities. Provision a separate empty PostgreSQL schema with credentials
   scoped to the 1.0 deployment.
2. Preflight the new deployment against its empty schema before opening 1.0
   ingress. Reject incompatible catalog, schema and definition bindings
   before running workflow instructions or changing committed work.
   The new 1.0 schema starts with its own checkpoints, journals, queued work
   and governance records.
3. Before admitting 1.0 work, rollback may resume the fenced preview deployment
   with its original store and binaries after fencing the 1.0 side. Once 1.0
   admits work, recovery uses the matching 1.0 packages and definitions with a
   fenced same-version backup restored into an empty schema. Fence the source
   writers and keep restored workers and ingress stopped until admissions
   and external effects after the backup boundary have been reconciled.
   Keep the deployment stopped if the lost interval cannot be reconciled.

## PostgreSQL deployment and recovery

- [x] Define the initial PostgreSQL workload and reference targets below. Record
  raw samples, operation counts, package identities, and the actual machine and
  database settings with the results.
- [x] Rehearse ordinary operation and worker loss from clean published packages.
  Run two processes against one PostgreSQL store with concurrently active DAG
  runs and contention for a single scarce pool. Observe the held capacity and
  queued work before restarting a worker. Confirm the committed run and child
  identities survive, the original lease still protects its work, competing
  runs progress after release, and every run reaches the expected terminal result.
  Record which process executed work and which resumed it.
  [PostgreSQL rehearsal and independent repeat](../eng/qualification/PostgreSqlPreview4/README.md#results)
  [Lease handoff follow-up](../eng/qualification/PostgreSqlPreview4/lease-handoff-follow-up-2026-12-06.md)
- [x] Extend the rehearsal to the reference load and history sizes. Measure wait
  reads, observers, outbox backlog and redelivery, governance retry exhaustion and
  pooled capacity conservation. Restore a PostgreSQL backup with admitted work and
  restart workers to reconcile its held and queued leases.
  [Mixed-load and fenced restore results](../eng/qualification/PostgreSqlV1/README.md#results-from-3980eaf7)
- [x] Walk the [reference environment procedures](releases/1.0.0-rc.1/operations.md#reference-deployment-drills) for lost workers, poison, resource quarantine,
  trusted stop proof, database access, telemetry, and safe destructive operations.
- [ ] Before approving each actual deployment, review authentication, secret handling,
  privileges and [alert delivery](releases/1.0.0-rc.1/operations.md#staging-access-and-alert-delivery)
  in that environment. If EKS
  is part of the support matrix, qualify its identity, deployment, and Job recovery
  in that environment.
  [Companion evidence](../eng/qualification/KubernetesCompanion/README.md) · [RC1 local drills and deployment exclusions](releases/1.0.0-rc.1/operations.md)

### Reference PostgreSQL workload and exit thresholds

Use two separate JIT worker processes, a callback-only ingress client and a
package-only controller. Use a dedicated local PostgreSQL 17.10 service with four
CPU cores, 2 GiB memory and the image ID recorded in the receipt. Record host OS,
CPU, available memory, .NET runtime, database settings and connection topology.
The reference run uses a loopback database on Windows x64 with Linux Docker.
Run the exact release candidate on each supported deployment before making
platform-specific performance claims.

Preload and retain 24 completed top-level runs through the public APIs, with at
least 200 committed workflow events. Run four measured waves of six typed
two-node DAGs and six ordinary durable workflows. Each wave reaches 12 live runs
before release. The DAG children contend for one two-unit pool in one governance
partition, with two held permits and four queued requests. Ordinary workflows
exercise typed ingress and remote output waits. Observe the DAGs through the
public terminal waits. Both paths publish once to a sink that survives restoration
and deduplicates on event ID. Derive the expected sink effects from the submitted
run identities and check each expected payload, with zero extra effects. Submit
a duplicate of each release event and check
both the accepted and duplicate dispositions. Include a provider-backed pressure
sample at the parked barrier of each wave and check final queue, outbox and lease
state after each wave drains.

For the first stable release (`1.0.0`), throughput, p95 latency and elapsed
restore time are **advisory**. Report every missed target and retain the
measurements for comparison. Require full duration, correct results, successful
restore, redelivery checks and complete drain. An expired workflow deadline,
failed handoff, incomplete run or unreleased resource blocks qualification.
The same timing policy applies to ephemeral throughput and p95. Its shutdown
and liveness checks remain mandatory. Preserve original prerelease verdicts.

| Gate | Reference target per repetition |
| --- | --- |
| Completion | All 48 measured runs return the expected typed results. |
| Performance (advisory for 1.0.0) | At least 0.5 completed top-level runs per second from first measured submission to final wave drain. Nearest-rank p95 ≤ 25 s separately for 24 DAG and 24 ordinary results, measured from start submission to typed terminal output. |
| Integrity and pressure | Zero failed runs, governance retry exhaustion, observer denials, over-reservation, poisoned outbox items, or duplicate sink effects. Record distinct wait projection reads, observer registrations, sampled external outbox backlog, dispatch attempts and matching releases. The final sample has no pending, retryable or claimed external outbox items and no outstanding leases. |
| Backup cut | Stop both source workers after committing a held lease, a queued successor and a published event whose sink effect is recorded and whose acknowledgement is still pending. Dump the source schema, restore into a separate empty database, and reopen exact keys, child IDs, waits and tickets. The cut restores all pre-backup admitted work. Demonstrate the cutoff with an event accepted only on the stopped source after backup. |
| Restore | Restore into the empty database and report time through drain against a 60 s target. Fresh workers resume the original protected child and drain its queued successor and outstanding outbox item. The published event redelivers with the same ID and one sink effect. Report dump duration separately. Check accepted ingress deduplication and zero remaining leases, reservations or queued requests. |

Require two independently initialized repetitions of the full workload and
restore scenario. Evaluate every threshold separately in each repetition and
retain all outcomes, including any failures.

These thresholds are initial release qualification targets for a small deployment.
They describe the sampled topology and workload. The backup result applies to a
fenced logical snapshot and a pre-existing idempotent external sink. Live backup
under writers, point-in-time recovery and nonzero loss windows need separate
operator procedures and evidence.

## RC1 qualification

- [x] Independently verify the exact RC1 source and package set, six ephemeral
  native configurations, compiled API, PostgreSQL load and fenced restore,
  worker-loss trials and engine verification. [Decision and limits](releases/1.0.0-rc.1/README.md#independent-qualification-decision)
- [x] Run the [short reference workload](releases/1.0.0-rc.1/operations.md#sustained-load) on both intended durable hosts with the original RC1 packages.
- [x] Run the [full-hour campaign and fenced restore](releases/1.0.0-rc.1/operations.md#rebuilt-rc1) on both hosts with the rebuilt packages and preserve the failed attempts.
- [x] Profile storage and repeat the [sustained load and restore campaign](releases/1.0.0-rc.1/operations.md#postgresql-scalability-rerun) with the optimized diagnostic packages. All three hosts passed.
- [x] Independently qualify the [optimized package set](releases/1.0.0-rc.1/README.md#optimized-rc1) and pass every sustained window and the 60-second recovery limit on both hosts. [All three runs](releases/1.0.0-rc.1/operations.md#optimized-rc1-qualification) passed with the recorded hashes. Requalify if any package changes.
- [x] Validate [local access and alert delivery](releases/1.0.0-rc.1/operations.md#local-access-and-alert-qualification) for the RC1 library prerelease. The release owner accepted the local deployment on December 14, 2026. Actual deployments retain their own access and alert checks.

## Stable package and publication gates

The [stable release runbook](../eng/stable/README.md) separates rehearsal, independent review, GitHub promotion and each registry dispatch. Track [release changes](../CHANGELOG.md) alongside these decisions.

- [ ] Extend prerelease-only version and tag validation to an explicitly approved
  stable release path. Rehearse exact `1.0.0` packing, native qualification, and
  clean restores without writing to public registries. Decide the author-signing,
  symbols and SourceLink policy and verify any resulting artifacts.
- [ ] Independently review the exact candidate. Pass strict OpenSpec validation,
  compiled acceptance and provider lanes, package and API guards, and the bounded
  native matrix using a single verified set of release packages. Record the
  reviewed tree and the evidence for each support claim.
- [ ] After publication approval, verify the stable tag, all twelve package
  identities and source hashes, and fresh consumer results from NuGet.org and
  GitHub Packages. Update the support matrix, installation guides, migration
  instructions, and evidence links with the actual release results.

The preview.4 worker-loss and reference load rehearsals establish measured local
recovery cases. Deployment qualification, operational recovery procedures,
compatibility, and stable packaging each require their own exit evidence.
