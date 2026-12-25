# Lease confirmation qualification

## Scope and review

The [amendment register](post-gate-amendment.json) identifies the reviewed proposal, canonical, runtime and provider checkpoints. Canonical synchronization in 64a87865 adopted both additions, with zero pending operations. The shared implementation in ad994d96 preserves the execution fence and introduces no public API, storage, schema or host option changes. Provider schedules and the restart workflow landed in 0b918f5c. See the [operator guide](../../../../docs/developers/protected-execution.md) for result interpretation and recovery.

## What changed at the two boundaries

A trusted caller can release capacity while a worker still owns the workflow. The accepted receipt determines the caller result. Inline publication can defer only with matching evidence and a durable pending token. An owner change, expired grant or stale version calls for revalidation. Only an eligible owner can publish. A repaired checkpoint and a legacy ID correction follow different transition rules.

The [transition tests](../../../../tests/OrcaCore.Engine.Durable.Tests/Driver/LeaseConfirmationTransitionTests.cs) enumerate all 24 publication state and signal pairs and every lexical phase. The [provider schedule](../../../../tests/OrcaCore.ProviderCertification/ResourceSettlementCertification.ConfirmationOwnership.cs) failed on 64a87865 with exhausted retries on all three providers. With the fix each provider passed both caller cancellation cuts. These cases hold the grant while checking replay, another unused ID, an ID supplied for a different token, the complete receipt, the same checkpoint version and the promoted group. A stale grant expires before the new owner reconciles. Another drive must preserve the single version increment and successor tickets.

The [process controller](../../../../tests/OrcaCore.Hosting.Tests/LeaseConfirmationRaceTests.Autonomous.cs) used four independent processes per database and three forced interruptions. Before acceptance the original ticket and waiter survived without a binding. After acceptance the confirmer died before returning. An ordinary start of the original instance repaired its terminal checkpoint without another confirmation. A fourth process verified unchanged release identity, promoted ticket, governance checksum and one workflow publication. InMemory recovery used the same surviving backing store.

## Local verification

Release runs on .NET 10. Counts overlap across filters and should not be added.

| Check | Result |
|---|---|
| Core lifecycle and composition | 86 passed |
| Repository infrastructure | 329 passed after refreshing the source inventory, task 7.20 counts and local package feed |
| Durable engine | 441 passed, including permission and lifecycle matrices |
| Ordinary Hosting | 212 passed under the D07 exact inventory |
| Explicit database restarts | Four passed on each database, including stale and fresh contenders |
| Confirmation and disposition | 19 InMemory, 22 PostgreSQL and 22 SQL Server passed, including deadline priority, incorrect tickets and partial evidence |
| Broader resource, governance, lease, lifecycle and composition filters | 246 ProviderCertification, 221 PostgreSQL and 209 SQL Server passed. Three opt-in resize measurements and four worker entry points were excluded |
| Protected integration and setup tests | 85 passed, one previously gated #77 case skipped and one pre-acceptance failure as described below |
| Negative control | All 13 R06 source changes applied in memory. Injecting the losing caller ID failed at the intended winner-ID assertion. The other 12 were checked for applicability only. |

## Separate Stage 2 dependency

The [earlier investigation](investigation.md) distinguishes a newer protected head before acceptance from a live owner after acceptance. The standalone four-wave posting test returned `TokenNotFound` during the integration run. It passed on an isolated repeat against the same branch. The run with just the two runtime files from d0718e29 passed. This establishes a separate delivery dependency. The trace of the uninstrumented failure does not establish its precise interleaving.

For combined qualification, the isolated export used 0b918f5c and Stage 2 at 66a148fc. The merged `src` tree was `0660e5d7ec9611892f21feb7c87ebdb70ac11ddd`. All 534 source entries matched that tree. No runtime file required manual conflict resolution. We retained the #144 PostgreSQL envelope observation test and sample entry point, kept the current canonical baseline for conflicting documentation and guard files, and combined Stage 2 schedules with the revised losing-ID control. We recaptured package identities, reconciled declaration counts, regenerated the resource inventories and dependent pins and checked R01 through R07. The isolated resource input inventory covered 229 distinct paths. Its sorted path and SHA-256 record digest was `26369ce91e26cd00b3e607fa355d84f04aa5541a6ed5c920b5482b98b212c578`.

All 11 confirmation cases per provider passed on this export. They included the pre-acceptance parent advance and both owner-held cancellation schedules. Four #77 PostgreSQL controls passed, covering unattended postings, missing rollback proof, attested rollback and verified stops across all four waves.

This is runtime integration evidence for the pinned revisions. The Stage 2 branch owns the pre-acceptance correction. Publication still requires resolving the independent contract and inventory conflicts on the actual merge tree, including AC-699 and AC-700, and regenerating pins there. No hosted CI, issue closure, model qualification or RC endurance claim is made.
