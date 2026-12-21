# Scheduler and interruption checks

Release builds on .NET 10.0.403. The provider checkpoint is 32a9116c. The following covers the continuation pump added on top of it.

## Admission and settlement

The prior implementation held both worker permits for an ordinary two-record reply for one workflow. The new [barrier tests](../../../../tests/OrcaCore.ProviderCertification/GroupedContinuationPumpTests.cs) observe both capacity pools, requests, actual attempts, body entry and settlement. All 18 passed. Five additional runs of those cases with the existing six refill cases passed 120/120. With seven blocked bodies the sixteenth workflow entered with at most eight visits and twelve active deliveries. A one-row read and a duplicate ordinary reply both left a path for another worker. Invalid batches never entered a step. A lost reply left leases recoverable with no immediate fallback.

An [untagged signal](../../../../tests/OrcaCore.ProviderCertification/ContinuationIdentityTests.cs) with another workflow in its payload previously counted as a successful visit. It now poisons only that attempt. The [stale-owner schedules](../../../../tests/OrcaCore.ProviderCertification/DurableContinuationCertification.cs) use registered worker bindings and require explicit grouping on the forwarding port. All fourteen passed on InMemory. The fallback tests use a separate port without that capability.

## Protected work

All 35 selected restart and settlement cases passed at e3cbc598, but 11 failed at f8ef86cf. Direct-driver fixtures assumed inline completion across mandatory scheduler yields. They now require a distinct, committed, pending wake before every additional bounded visit. This exposed a product defect. A two-pool settlement checkpoint could leave all fibers blocked while reconciliation was still runnable. The materializer now preserves a wake for that obligation. The tests also compare the provider retry date with the serialized signal. A 61-case InMemory run covering restart, settlement and stale-owner schedules passed after the corrections.

## Process loss and rollout

[Interruption tests](../../../../tests/OrcaCore.ProviderCertification/GroupedRecoveryCertification.cs) seed four deliveries, lease three and interrupt the claimant before dispatch or after one successful settlement. PostgreSQL 17 and SQL Server 2022 each passed both cases with real process termination, separate connections and a replacement client. InMemory passed both with same-store replacement. Provider time was controlled. A still-live lease blocked both paths, expiry admitted an ordinary reader and then the grouped replacement, and old marks, poison, release and ownership could not overwrite new outcomes. The test isolates storage and authority. It makes no claim about a third-party transaction.

A separate SQL Server probe built the actual preceding 3cd3902e source. Two tagged records excluded the other client. With one retained worker target missing the ordinary reader granted another client a simultaneous claim in either order. This combination fails PR-080 qualification. Before rolling forward or back, drain and fence incompatible readers and writers or verify a migration, including future writes. A smaller grouping limit does not fix the older reader. No migration is performed by these tests.

Review exposed two more cases. A valid JSON envelope with an invalid or empty GUID threw during conversion and was retried. A pair of live owners with one wake each could repeatedly refill a one-row read without a clock tick. Both reproduced before the corrections. The pump now poisons malformed identifiers independently and cancels speculative refill when a visit completes. Successful settlement, recovery, polling and hints still provide independent opportunities to claim work.

The PostgreSQL retry probe passed 11/11 cases on the first scheduler revision. All ten contested second entries preceded release, six with two hosts. No exact-package or release claim follows.

The integration run passed 22 cases including the two #126 hosted defaults, #77 two-worker loading bays, protected fan-out, offline replacement, attested rollback and verified-stop recovery. The separate unknown bank outcome remains subject to quarantine. Retry and cost measurements belong to the [qualification matrix](verification.md). These runs do not qualify a release.
