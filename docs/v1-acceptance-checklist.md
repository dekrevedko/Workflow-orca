# OrcaCore 1.0 acceptance checklist

Status: GUIDE. Open release gates for the reviewed surface at `90dbb335`.
Preview.4 is the published test baseline. Record the candidate source, exact package
hashes, environment, results, and owner decision at each exit.
[Support and measured limits](production-readiness.md) ·
[Preview.4 publication record](releases/0.1.0-preview.4/published-2026-12-05.md)

## Support and compatibility

- [ ] Approve the 1.0 support matrix. Start with .NET 10, ephemeral execution, and
  PostgreSQL-backed durable workflows and typed DAGs. Qualify PostgreSQL 17 first
  and name the host and database versions that receive support. Publish the
  development/test in-memory role and experimental SQL Server tier explicitly.
  Declare the bounded native ephemeral profiles and any companion deployment
  included in the release claim.
- [ ] Freeze the application API, diagnostic and exception codes, and the
  separately versioned advanced provider contract. Document changes that require
  a new workflow or DAG definition version and how 1.x deprecations will be
  handled. Compare the candidate's compiled public surface and package graph
  against the approved declarations.
- [ ] Decide which persisted checkpoints, events, governance records, and schemas
  carry forward. A fresh 1.0 store is the proposed greenfield starting point.
  If preview data must survive, identify the exact supported versions and
  rehearse a migration with live durable state. Document old-writer fencing,
  unsupported format diagnostics, restore, and rollback steps.

## PostgreSQL deployment and recovery

- [ ] Pick the supported workload and size before setting a release threshold.
  Record concurrent runs and hosts, lease-pool and partition contention, pending
  waiters and observers, history size, ingress and outbox work, and hardware and
  database configuration. Agree on throughput, tail-latency, unplanned recovery
  time, and acceptable failed or retried operations. Keep raw samples and operation
  counts together with their targets.
- [x] Rehearse ordinary operation and worker loss from clean published packages.
  Run two processes against one PostgreSQL store with concurrently active DAG
  runs and contention for a single scarce pool. Observe the held capacity and
  queued work before restarting a worker. Confirm the committed run and child
  identities survive, the original lease still protects its work, competing
  runs progress after release, and every run reaches the expected terminal result.
  Record which process executed work and which resumed it.
  [PostgreSQL rehearsal and independent repeat](../eng/qualification/PostgreSqlPreview4/README.md#results)
- [ ] Extend the rehearsal to the agreed load and history sizes. Count duplicate
  committed effects, wait reads, observer saturation, outbox backlog and redelivery,
  governance retry exhaustion, and pooled capacity conservation. Compare timings
  with the agreed limits. Exercise a PostgreSQL backup and restore with admitted
  work, then restart the consumers and reconcile held or quarantined leases.
- [ ] Walk the operator procedures for lost workers, poison, resource quarantine,
  trusted stop proof, database access, telemetry, and safe destructive operations.
  Review the deployment's authentication, secret handling, and privileges. If EKS
  is part of the support matrix, qualify its identity, deployment, and Job recovery
  in that environment.
  [Companion evidence](../eng/qualification/KubernetesCompanion/README.md)

## Stable package and publication gates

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

The preview.4 rehearsal addresses one bounded worker-loss case. The load envelope,
operational recovery procedures, compatibility decision, and stable packaging gate
each have their own exit evidence.
