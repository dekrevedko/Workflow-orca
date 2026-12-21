# Scheduler and interruption checks

Release builds on .NET 10.0.403. The provider checkpoint is 32a9116c. The following covers the continuation pump added on top of it.

## Admission and settlement

The prior implementation held both worker permits for an ordinary two-record reply for one workflow. The new [barrier tests](../../../../tests/OrcaCore.ProviderCertification/GroupedContinuationPumpTests.cs) observe both capacity pools, requests, actual attempts, body entry and settlement. All 18 passed. Five additional runs of those cases with the existing six refill cases passed 120/120. With seven blocked bodies the sixteenth workflow entered with at most eight visits and twelve active deliveries. A one-row read and a duplicate ordinary reply both left a path for another worker. Invalid batches never entered a step. A lost reply left leases recoverable with no immediate fallback.

An [untagged signal](../../../../tests/OrcaCore.ProviderCertification/ContinuationIdentityTests.cs) with another workflow in its payload previously counted as a successful visit. It now poisons only that attempt. The [stale-owner schedules](../../../../tests/OrcaCore.ProviderCertification/DurableContinuationCertification.cs) use registered worker bindings and require explicit grouping on the forwarding port. All fourteen passed on InMemory. The fallback tests use a separate port without that capability.

## Protected work

All 35 selected restart and settlement cases passed at e3cbc598, but 11 failed at f8ef86cf. Direct-driver fixtures assumed inline completion across mandatory scheduler yields. They now require a distinct, committed, pending wake before every additional bounded visit. This exposed a product defect. A two-pool settlement checkpoint could leave all fibers blocked while reconciliation was still runnable. The materializer now preserves a wake for that obligation. The tests also compare the provider retry date with the serialized signal. A 61-case InMemory run covering restart, settlement and stale-owner schedules passed after the corrections.

## Process loss and rollout

[Interruption tests](../../../../tests/OrcaCore.ProviderCertification/GroupedRecoveryCertification.cs) seed four deliveries, lease three and interrupt the claimant before dispatch or after one successful settlement. PostgreSQL 17 and SQL Server 2022 each passed both cases with real process termination, separate connections and a replacement client. InMemory passed both with same-store replacement. Provider time was controlled. A still-live lease blocked both paths, expiry admitted an ordinary reader and then the grouped replacement, and old marks, poison, release and ownership could not overwrite new outcomes. The test isolates storage and authority. It makes no claim about a third-party transaction.

### Mixed worker versions

The old ordinary reader (`3cd3902e`) and new grouped reader (`9f06dbd4`) ran in separate processes against the same newly initialized database. Each provider assembly matched its isolated source build. Two continuation records shared a stream and activation. The first reader claimed a single record with a five-minute lease. The competing reader then tried to claim the sibling. Successful exclusion required an empty read during the live lease and exactly the sibling after settlement. Native database reads checked stream identity, target tags and live deadlines. Each order used two matching targets or cleared one target in storage after append.

| Database | First reader | Both tagged | First target missing | Second target missing |
| --- | --- | --- | --- | --- |
| PostgreSQL 17.10 Alpine | Old | Excluded | Excluded | Excluded |
| PostgreSQL 17.10 Alpine | New | Excluded | Excluded | Excluded |
| SQL Server 2022 16.00.4255 | Old | Excluded | Excluded | Excluded |
| SQL Server 2022 16.00.4255 | New | Excluded | **Overlap** | **Overlap** |

In both overlaps the old SQL Server reader claimed a sibling during a live lease. Both IDs remained claimed on the same stream at the database clock. A separate old-only SQL Server control also reproduced overlap with either target missing. The decisive factor for the mixed pair was which version read second. These probes cover continuation-only selection. They establish neither duplicate execution nor the safety of broader selectors, arbitrary legacy data or an entire rolling deployment.

**Cutover requires PR-080 proof for both existing and future records.** If writers cannot guarantee valid matching targets, drain and fence incompatible readers and writers before switching or use a separately verified migration that preserves outstanding obligations. Apply the same rule to binary rollback. A smaller read or zero extra records cannot fix the older reader. These probes performed no production migration.

## Scheduler regressions

Review exposed two more cases. A valid JSON envelope with an invalid or empty GUID threw during conversion and was retried. A pair of live owners with one wake each could repeatedly refill a one-row read without a clock tick. Both reproduced before the corrections. The pump now poisons malformed identifiers independently and cancels speculative refill when a visit completes. Successful settlement, recovery, polling and hints still provide independent opportunities to claim work.

The PostgreSQL retry probe passed 11/11 cases on the first scheduler revision. All ten contested second entries preceded release, six with two hosts. No exact-package or release claim follows.

The integration run passed 22 cases including the two #126 hosted defaults, #77 two-worker loading bays, protected fan-out, offline replacement, attested rollback and verified-stop recovery. The separate unknown bank outcome remains subject to quarantine. Retry and cost measurements belong to the [qualification matrix](verification.md). These runs do not qualify a release.
