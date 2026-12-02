# E08 final master integration evidence

Date: 2026-11-27. Status: complete; [independently approved by Astra 6.2](E08-master-sync-astra-review.md).
The original E08 case approval and archive remain immutable.

The final master fetch advanced to `131cfbd01e225c942ddc6d920839f812c0a3cbef`
(first usable addressed DAG wake, PR #49). The original E08 closeout was preserved
at `e25356bed3425b6a3331e5af7ed4987495c5a698`. The tested two-parent merge is
`78746a89542907b9915b75c409404cf73053ffbd`, tree
`11a92934826e9a3a57a45c8899f352a91a0d9971`, with exactly those two commits as
parents. Master is integrated and unchanged at the pre-freeze and final-review
fetches. [Approved differential design](E08-master-sync-test-design.md) ·
[Astra design/candidate review](E08-master-sync-design-review.md)

## Fresh results on the merged tree

| Qualification | Actual result |
|---|---|
| Complete ephemeral project | All 691 required display names passed, zero additional/skipped/failed rows |
| Complete core project | All 408 required display names passed, zero additional/skipped/failed rows |
| Maintained selected guard wrapper | All 47 required display names passed, zero additional/skipped/failed rows |
| Complete required guard lane | All 324 discovered `Disposition=Infrastructure` display names passed, zero skips/failures, exact discovery/TRX agreement |
| Incoming in-memory first-usable-wake schedules | All five discovered schedules passed, zero skips/failures |
| Exact package/source/API qualification | Twelve fresh packages; every packed DLL equals its current merged Release assembly; private and standard feeds have identical bytes |
| Strict OpenSpec validation | All 37 items passed: 21 active changes and 16 canonical specs |
| Qualification validators | All 42 checks passed |
| Workflow routing | Both event filters cover 1,044 owning paths; all five negative controls reject |
| Historical wait compatibility | All 44 authenticated comparisons pass |
| Semantic input attestation | All 721 selected input paths and their byte hashes match the original E08 tested cut; zero added/deleted/modified semantic inputs |
| Incoming provider/certification preservation | All 117 selected source, migration and certification inputs match master |

The 47 selected guards are a subset of the 324 full-lane rows. They are not 371
distinct guard tests. The full lane includes the exact public API baseline,
package source/feed/current-assembly comparison, both canonical amendment and
history chains, complete source inventory and declaration accounting. ExpectedRed
planning sentinels are outside this positive lane, as in maintained CI; they
receive no passing credit. Native exits are zero and successful completed TRX
summaries, all outcome counters and unique exact names are validated.

Qualification ran locally on Windows x64 with .NET SDK10.0.403. The full guard
child process explicitly received the fresh standard feed through
`ORCACORE_PUBLIC_API_PACKAGE_FEED`; its effective path and package hashes are
retained. The ordinary runtime wrapper deliberately clears supplied feeds. The
five in-memory schedules cover both cursor/append orders, delivery/claim/history
retention and both collision rollback cases. No fresh PostgreSQL/SQL Server
container or hosted Actions execution is claimed.

## Conflict reconciliation and preserved authority

Seven conflicts affected shared corpus, historical registry, declaration
crosswalk and task accounting files. The automatic merge also needed its two
whole-canonical-content pins reconciled. Both parent amendments' exact registry
rows, approvals, ancestor assertions and authenticated predecessor projections
remain. No guard was removed or replaced by a broad exemption.

The recomputed combined provenance record has 248 rows /66,474 bytes, SHA-256
`41d3f7d5982ef3fb05ebc6495595aa24b6fe78eb4609751b05e1e72c05c4bf10`:
211 synchronized, 34 superseded, three declared new-capability rows outside
canonical and zero pending. Removing the incoming wake row reproduces E06's
247-row record. Removing the four E06 rows reproduces master's 244-row record.
The native corpus guard recomputes and compares this record on the merged commit.

The 16 complete canonical files produce content-record SHA-256
`9ee2d65b752a930dbf7d763bb06ffb771fda0a51a46b5106515392b959178ff2`.
The 58 active capability directories /4,665 bytes hash to
`cf8b19f3c4fd42e056115c2b2c2b0ddbfa541b7739401b92a0b2de2cfa60a41d`.
The new [integrated provenance artifact](../../../openspec/changes/repair-ephemeral-continuation-commit-boundaries/artifacts/e08-integrated-openspec-provenance-2026-11-27.md)
retains both former current artifacts and the incoming proposal in a permanent
53-entry predecessor catalog, SHA-256
`6cee0a7d6e6ecb079af80d3b56b1e1ff99187ceb6518d8e96246dac59da36437`.
Every predecessor file and both older full-content projection chains remain
checked. The combined inventory is 441 physical files /1,838 declarations and
285 active files /1,150 declarations; all 866 retired dispositions are unchanged.

The package fixture preserves the branch's `OrcaCore` and
`OrcaCore.Engine.Ephemeral` source digests and master's four changed provider
package digests. The remaining six package rows are unchanged parent inputs.
All twelve were freshly packed after the merged Release build, with hashes and
packed/current DLL equality retained. Provider implementation, migration and
certification bytes equal incoming master; its [database qualification](../../../openspec/changes/retain-first-usable-dag-wake/artifacts/qualification.md)
keeps its own source cut and scope.

## Carried model results and diagnostic attempts

The machine attestation compares selected path sets, Git blobs and byte SHA-256s
against `5292f94b`: all nine adopted model directories and imports, wait ownership
inputs, verification scripts, common/dedicated runners, tool/bootstrap/build pins,
registry/required-name authorities, three workflows, complete owning ephemeral/
Core/OrcaCore abstraction and test trees, and eleven canonical capabilities.
Astra's pre-audit added the unchanged wait canonical file, bringing the comparison
from 720 to 721 inputs. That was an evidence-list correction, with no source edit.
All 44 broader changed paths are separately classified as provider/shared-guard,
provenance, provider requirements or closeout records. Broad captured provenance
is not asserted byte-identical.

The original 216 profiles, 28 focused wait profiles and six runner cases retain
their actual E08 tested revision and outcomes; they were not rerun on this merge.
The twelve historical complementary wait searches keep `66f0bc15` and their
original finite bounds. The six original joint searches remain inconclusive.
Unchanged semantic inputs and fresh historical checks support carrying those
results; they do not create a new checked unbounded refinement.

Two diagnostic attempts are retained without passing credit. A pre-merge trial
failed the incoming ancestor assertion while HEAD was still the old parent. An
initial full-guard attempt observed two missing-standard-feed setup failures and
was stopped. Those guards use `artifacts/phase0-packages` regardless of the API
feed variable. Twelve newly packed packages were copied there and hash-checked,
then the complete 324-row lane was rerun successfully on the same source commit.
The successful runtime wrapper was not unnecessarily repeated.

## Portable record and handoff

The [machine evidence](E08-master-sync-evidence.json) records all names, native
commands/exits, semantic/provider comparisons, package hashes, strict validation
and diagnostic classifications. Its [archive](evidence/2026-11-27-E08-master-sync.zip)
contains 893 reopened, hash/length-verified entries /3,650,402 bytes, SHA-256
`12d69d204325f8fff5293c1c0973384f1e64c3d7a5f943ca300e2858f9ec3271`.
Raw TRXs/logs, fresh packages, semantic input copies, reconciled source and replay
helpers are retained. The four original E08 report/review/machine/archive records
are byte-identical to the preserved closeout checkpoint.

The archived execution controllers retain this workstation's private SDK setup.
For another checkout, use the maintained commands in the [reproduction guide](qualification.md)
with the SDK selected by `global.json` and fresh output directories. Full
Infrastructure additionally requires the freshly packed standard
`artifacts/phase0-packages` feed, as shown in CI, and the explicit API feed variable.

The [current area record](area-coverage-2026-11-27.md) and
[main ledger](../../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md)
record the [approved final integration verdict](E08-master-sync-astra-review.md). Qualification
remains finite and local, with the original case limits unchanged. The
[durable next-area plan](../../../docs/implementation/tla-durable-verification-plan-2026-11-27.md)
is a later D00 entry plan. No durable implementation or publication has started.
