# E02 — retry authority and physical capacity evidence

Date: 2026-11-27. Status: complete; independently reviewed by Astra 6.2.
Final independent verdict: [Astra 6.2 review](E02-astra-review.md).

Tested integration checkpoint: `b0a39d418edeafde3d61917128fdce4d655be8ab`, tree
`eaaa144fba1715aa17ab5dc57e6e8868632c679e`, on
`codex/ephemeral-tla-coverage-plan`. The initial master fetch found
`a8c89472d3f87c550b8489eebdb546d29893562b` integrated. A later fetch found the
durable lease-recovery work at `5051a2301ce0fd00674b3857e1701fb2198b11ca`.
E02 was checkpointed as `0363e1f5` and that master was merged before final tests.
The runner's tracked-diff hash is SHA-256 of empty input. Closeout adds evidence,
review and status documentation; executed model/configuration, C# fixture, runner,
inventory and owning source remain those of the tested checkpoint. Production
source has no difference from the integrated master.

## Results

| Check | Actual result |
|---|---|
| Eight normal TLC profiles | All seven safety/structure properties pass with complete exploration and deadlock checking: 744,852 generated / 241,652 distinct across the eight searches, zero queued; largest layout 533,076 generated / 164,797 distinct |
| Seventeen ordered witnesses | Every profile reaches its named target and violates exactly its configured `No*` invariant |
| Ten model mutations | Each violates its configured contract property; parse/type/resource failures receive no mutation credit |
| Complete ephemeral Release suite | 603 passed, 0 failed, 0 skipped; 61 new expanded E02 rows in seven declarations |
| Inventory/task/corpus guards | 20 passed, 0 failed, 0 skipped on the merged checkpoint |
| C# early retained-release control | Isolated RetainUntil release-before-wrapper mutation: both pool/throttle exact-lease rows fail for active slot 0 when 1 is required |
| C# changed retry-operation control | Isolated clearing of LogicalOperationKey in BlockForRetry: all 24 overlap rows fail exact operation identity, with occurrence 2 instead of retained occurrence 1 |
| C# shared mutable root control | Isolated removal of root attempt detachment: eight root overlap rows fail with retry input 71 instead of 17; all 16 branch/item controls pass |

[E02-evidence.json](E02-evidence.json) records all 35 profile outcomes/state counts,
61 exact credited runtime names, 20 guard names, mutation source/test hashes and
diagnostics, and all 160 retained entries' SHA-256/lengths. The
[qualification archive](evidence/2026-11-27-E02.zip) contains full per-profile TLC
inputs/logs, runner results and its 767-path source manifest, passing runtime/guard
TRXs/logs, three intentional-negative TRXs/logs/results, the production mutation
reproducer, fixture and runner scripts. All entries were reopened and hash-checked.
Downloaded tools, binaries and TLC state databases are excluded. Archive SHA-256:
`89a8f822624caeb399038c6a11947a2b41775506b544882ef58a6643e83359c3`.
SDK 10.0.403, private Temurin 21.0.9+10 and TLC release v1.7.4 ran locally on Windows
x64. No hosted CI execution is claimed.

## Delivered checks and review corrections

The [reviewed design](E02-retry-capacity-test-design.md) was approved before
implementation by the [separate design review](E02-astra-design-review.md). The
[model and profiles](../ephemeral-retry-capacity/README.md) and
[source/test crosswalk](../ephemeral-retry-capacity/crosswalk.md) implement RC01–RC07.
E01's result election is an input to this retry model; authored C# tests still run
the actual election, policy and governance together.

The overlap matrix covers root/branch/item, zero/delayed backoff, old return/throw
and old completion before/after retry success. The first body mutates its detached
input in place to 71, then supplies stale marker 99. Both admitted contexts retain
one exact operation ID with ordinals 1/2 and input 17; only retry marker 22 survives.
The pre-winner root cut checks the real StateObject as well as the published
CopyState snapshot. Published snapshots are not presented as live-state evidence.
Budget/eligibility controls separately cover returned failure, thrown original
failure, timeout, excluded `SFE-TYPE-` failure and timely success.

Governed rows distinguish old business return from completion of its actual
lifetime-wrapped task. Neither failed acquisition nor a held physical observer
permits retry dispatch. Real exact lease tests prove transferred Dispose is
idempotent and cannot debit a later owner's slot. Public cancellation tests cover
delayed-before-due and zero/delayed capacity-blocked retries, preserving Cancelled
after time advances and physical work settles. A distinct rival can hold the only
slot while the cancelled victim settles; no FIFO preference is asserted.

Two labeled internal component rows use real lifetime, cancellation scope and
capacity coordinator objects. They await the actual cancellation or capacity-release
task to isolate callback-only and release-wrapper-only final settlement owners.
The physical slot is already released, a rival holds it, and the victim receipt
remains pending until that final owner returns. These complement the authored
facade tests; they are not relabeled as public end-to-end flows.

Astra's implementation review led to independent policy/settlement oracle guards,
a restricted completed Quiet action, separate timeout transfer and policy actions,
and ordered witnesses for rival-at-receipt, all three queued cancellation stages,
and synchronous release/rival admission before policy. The stale-publication red
requires retry success before old physical return before overwrite; double release
requires an already released transferred lease plus a held successor. Mutable input
71 and live-root observation strengthen detachment checks. A first C# mutation run
also exposed cleanup termination masking some primary assertions with cancellation;
the fixture now tolerates that expected cleanup cancellation, and all final negative
diagnostics are specific assertions rather than hangs or cleanup failures.

No implementation defect was established. E02 changes verification and its required
bookkeeping, with no runtime repair.

## Integration, bookkeeping and limits

Master's parallel work adds durable sources/tests/models and runner provenance;
it does not change ephemeral runtime/core/test sources. The merge retains both
runner extensions and reconciles the inventory/guard/task-note counts. Final totals
are 434 physical files / 1,807 declarations and 278 active files / 1,119 declarations.
Relative to master, E01/E02 together add two files / thirteen declarations; E02's
own addition is one file / seven declarations. The 866 retired declaration rows
and their independent disposition digest remain unchanged.

Qualification is finite safety: one victim occurrence, at most two attempts,
zero/delayed backoff, capacity-free/capacity-one, and at most one distinct rival.
Callbacks, user work and rival service can remain blocked forever. No fairness,
liveness, arbitrary request stream, durable leasing, process recovery, external
effect guarantee, global host shutdown or item-permit conservation is claimed.
Capacity-free empty release wrappers are projected out because they do not await
physical completion. The model's status is observed after adapter method return;
it makes no claim that internal failure publication waits for local disposal.
Grant plus lane admission is projected into one action; E04 owns the omitted
grant-before-lane races. Ready cancellation after delayed due is model-level
coverage; public rows control before-due and failed-acquisition cuts.

Reproduce the normal checks from the root with a matching SDK:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-retry-capacity -ModuleName EphemeralRetryCapacity
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release
dotnet test tests/OrcaCore.DeveloperSurface.Guards -c Release --filter 'FullyQualifiedName~RecoveryCrosswalkInfrastructureGuards|FullyQualifiedName~TaskAccountingGuards|FullyQualifiedName~OpenSpecCorpus'
```

For negative controls, check out the recorded integration checkpoint and run the
archived `controls/run-production-mutations.ps1`, adapting its repository/SDK/output
parameters. It creates a separate detached checkout, mutates one owning source at
a time, restores exact original bytes in finally, validates result identities and
diagnostics, and records hashes. Final controls ran against the same merged checkpoint.
All three task-created scratch checkouts were verified restored and removed; their
evidence is retained. Next case: E03, after a fresh master sync and design review.
