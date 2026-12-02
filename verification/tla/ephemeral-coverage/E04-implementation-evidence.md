# E04 — exact resource-grant authority and regression evidence

Date: 2026-11-27. Status: complete; independently reviewed by Astra 6.2.

Tested checkpoint `10713b025da2d428eeea2fef40970059da62765c`, tree
`b308202d3de4d55e46d88dd7436dad635605170e`, is on
`codex/ephemeral-tla-coverage-plan`. Master
`2e1afcc2f70e71e6554074a785984c8ccb64b121` was integrated before work and remained
unchanged at periodic/checkpoint fetches. Design and Astra approval were committed
as `dece83a7` before implementation. Final model provenance records an empty tracked
diff. Closeout adds evidence/review and status documentation; executed code, tests,
model/configuration, runner and inventory remain those of the tested checkpoint.

## Result

E04 reproduces and fixes three actual ephemeral implementation defects:

1. A failed resource acquisition consumed the resumed event before any body entered.
   Event removal now follows successful capacity admission.
2. An older A waiter could match a newly allocated equal-text block after timer
   rollback/re-entry, and run B using A's grant while B's own limit was saturated.
   The continuation now captures and matches the exact fresh FiberBlock reference.
3. A producer's old off-lane finally could remove a newer map-held grant on the same
   fiber. Map cleanup now runs inside its owning lane callback. Only its private,
   untransferred lease remains for outer finally. Captured map-disposal errors retain
   the original `:release` boundary and cannot mask an earlier resume failure.

| Check | Actual result |
|---|---|
| Three normal TLC frames | All eight configured structure/contract properties pass with deadlock checks: 877 generated / 450 distinct across searches, zero queued |
| Redundant outer-check positive control | Complete: 313 generated / 170 distinct, zero queued; an ordered witness also exercises the changed edge |
| Fifteen ordered witnesses | Each reaches its named cut and exactly its configured invariant counterexample |
| Eight model mutations | Each fails its named property; stale grant reaches an actual B capacity violation, foreign cleanup fails at the intermediate map loss |
| Full ephemeral Release suite | 625 passed, 0 failed, 0 skipped, including sixteen new E04 rows |
| Full core Release suite | 408 passed, 0 failed, 0 skipped |
| Inventory/task/corpus/shutdown/package guards | Final 28 passed, 0 failed, 0 skipped |
| Actual baseline reproductions | Two runs per defect: each event run fails both contended rows and passes both uncontended controls; each stale-block run executes victim B prematurely; each old-cleanup run observes held B fall 1 → 0 |
| Final isolated C# repair reverts | Event consumption: 2 exact failures / 2 passing controls; record value equality: 1 wrong B dispatch; old off-lane cleanup: 1 held-slot 1 → 0 failure |
| Source/package validation | Full solution builds after restoring missing assets; twelve exact packages packed. All twelve frozen package DLLs equal their current Release DLLs; only the ephemeral package content fingerprint changes |

The [evidence manifest](E04-evidence.json) records revisions, all 27 profile results,
16 credited runtime names, 408 core and 28 guard names, both historical red attempts
per defect with exact source/test input hashes, all three final mutation matrices,
and twelve package/source/assembly digests. The [archive](evidence/2026-11-27-E04.zip)
contains 157 verified entries / 533,353 bytes. SHA-256:
`cdaf6987757a6a02faa8a011c7756170d93022090014da52158579da24f3bc17`.
It retains complete model/config/log copies, the 852-path runner source manifest,
positive and intentional-negative TRXs/logs, original per-defect source/test copies,
mutation reproducer and package validation records. Binaries, downloaded tools and
TLC state databases are excluded. These are local Windows x64 runs using SDK
10.0.403, private Temurin 21.0.9+10 and TLC release v1.7.4; no hosted CI is claimed.

The first package-aware guard attempt passed 27/28. Its feed had been packed before
the freeze commit, so commit-dependent assembly metadata differed from the later
Release build. The original failure is retained. All twelve packages were repacked
from frozen outputs in a new isolated feed, their DLLs independently matched, and
the same complete 28-test guard set passed. No source fingerprint was changed to
hide that binary mismatch. The maintained source-provenance capture/manual-review
workflow updates only OrcaCore.Engine.Ephemeral from `a6305e48…` to
`f0b1289754ec84f864451562c90256cdc65eb6ef5593ba6173bb9da6ddd000fb`.

## Correspondence and executable cuts

The [approved design](E04-resource-grant-test-design.md), [design verdict](E04-astra-design-review.md),
[protocol/contract](../ephemeral-resource-grant/README.md) and
[crosswalk](../ephemeral-resource-grant/crosswalk.md) distinguish physical capacity,
exact block identity, map ownership, terminal fences and settlement.

The actual stale-block witness uses public Delay/Parallel and a throw-once control
predicate, with the timer's real failed-dispatch/retry behavior. The restored scope
can recreate the same fiber/text while old asynchronous resource work remains owned.
Both A and B wait-depth snapshots are established before releasing only A. A's real
completion proves old cleanup ran while B's holder still executes. No public
WhenFirst policy or invented generation reuse is assumed.

For old cleanup, A's producer is held after its real enqueue while its lane consumer
advances to B. A separate post-transfer observer holds B before consumption. When
A's producer finishes, B must still own its slot. The C# baseline and final repair
revert fail at that intermediate count; no subsequent unbacked body is credited.

Eight pool/throttle cases hold an actual earlier sibling lane item. Natural Return
projection failure leaves the execution token unsignalled, and must produce zero
post-terminal map transfers and body calls; live controls transfer/execute once.
Public cancel/terminate rows instead observe propagation of the exact queue token
before releasing the earlier lane owner, so pre-item token cancellation is not
misidentified as the scheduler's terminal check. Two deliberate post-transfer
observer failures return unused capacity and preserve selected failure code/message.
Native release failures remain invariant-breach handling, not a fabricated normal
failure injection.

Read-only governance snapshots and an optional internal Acquired/Transferred
observer expose those real boundaries outside governance/visibility locks while
ownership is held. They add no public API and no ordinary await with null defaults.
All barriers open in finally. The detached mutation checkout was verified restored
and removed. The diagnose workflow's feedback loops now pass, and preventive rules
are embodied in exact admission, block identity and lane-owned map access rather
than a broader unrelated refactor.

## Model corrections and limits

Astra required the outer check and enqueue to be separate, and showed an initially
vacuous dropped-precheck control. Final witnesses record private grant before
terminal failure, checking before failure/queue afterward, and actual queuing after
the removed guard observed terminal. The retained lane fence keeps the latter safe.
Reporting only zero bodies would miss an illegal map transfer because the adapter
also has a later terminal return; the model and C# observers check both cuts.

The positive newer-map witness now records B already installed when A's producer
actually returns. Replacement and missing-block witnesses retain the exact block
seen at rejection. Ownership must be pairwise disjoint and no ungranted identity
can release. A release wake grants no authority; the persistent abstract latch
permits rechecks, not channel-token/FIFO/progress claims.

Qualification covers three small Single/Replacement/Consecutive frames, at most
two continuation/block identities and two resource kinds/holders. The full timer
and join machines are imported through executable witnesses. Required internal
work has independent enabledness checks, and explicit resting requires victim
settlement. There is no fairness, unbounded arrival, durable lease, quarantine,
process-recovery or external-effect guarantee. The operator action projects an
already-propagated token cut. In-lane completion and a later parent/command boundary
are distinguished; no user gap is invented inside End/merge.

The resumed-event cases assert every exposed public field plus typed payload and
one-use visibility. Public EventEnvelope has no causation member despite the current
canonical requirement; this existing discrepancy is explicitly assigned to E06
before area completion. Broader timer rollback payload/producer composition also
remains E06. E04 does not claim those absent checks.

E04 adds one source / five declarations. Final inventory is 436 physical files /
1,815 declarations and 280 active / 1,127 declarations. The 866 retired rows and
independent disposition digest remain unchanged. The [final Astra review](E04-astra-review.md)
records source correspondence, retained bytes and final closeout digests.

Reproduce from the root with a matching SDK:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-resource-grant -ModuleName EphemeralResourceGrant
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release
dotnet test tests/OrcaCore.Core.Tests -c Release
```

The archived mutation script creates a separate checkout of the tested HEAD and
restores original source bytes after each targeted revert. Adapt repository, SDK
and output paths. Guard validation additionally uses the frozen package feed and
the 28 selected test identities retained in its TRX and manifest. Continue automatically with E05 after
master synchronization and its own Astra design gate.
