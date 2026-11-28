# E03 — shutdown admission and stable quiescence evidence

Date: 2026-11-27. Status: complete; independently reviewed by Astra 6.2.

Implementation checkpoint `9c1d8123b5bd0f017f0b9f995de90bf06d1c7b4e`, tree
`095783ec432f559ad01343b9f2ffe5f67944a168`, is on
`codex/ephemeral-tla-coverage-plan`. Entry merged master
`2e1afcc2f70e71e6554074a785984c8ccb64b121` as `df566d96`. Incoming DAG
journey/worker changes did not affect ephemeral/core owning source. Inventory
conflicts were reconciled before design. The design was committed with Astra's
pre-implementation approval as `5220bdb7`. Periodic fetches and the final checkpoint
fetch retained that master. Production source has no difference from master.

## Results and retained evidence

| Check | Actual result |
|---|---|
| Six normal TLC searches | All seven properties pass with deadlock checks, 31,799,838 generated / 5,887,011 distinct across searches, zero queued; largest layout 21,554,574 generated / 3,864,056 distinct |
| Fourteen ordered witnesses | Every named target reached with exactly the configured invariant counterexample |
| Nine model mutations | Every configured contract property violated on the intended source cut; no parse/resource failure earns credit |
| Full ephemeral Release suite | 609 passed, 0 failed, 0 skipped; all 141 shutdown rows pass, including six new rows |
| Inventory/task/corpus/shutdown guards | 27 passed, 0 failed, 0 skipped |
| C# PrematureTimerDone control | Both stable-zero rows fail with Completed where Incomplete is required; both observer-finally adjacent rows pass |
| C# IgnoreEnteredSweep control | Both rows fail with one pending owner where two independently held owners are required |

[E03-evidence.json](E03-evidence.json) records exact model outcomes/counts, 141
credited shutdown display names (135 existing and six new), all selected guard
names, two production mutation source/test hashes and diagnostics, and retained
entry lengths/digests. The [portable archive](evidence/2026-11-27-E03.zip) retains
per-profile model/config/log inputs, runner manifest/results, fixture and runner
scripts, passing full-suite/guard TRXs/logs, entry shutdown baseline and both
intentional-negative TRXs/logs/results/reproducer. Every entry is reopened and
hash-checked. Downloaded tools, binaries and TLC state databases are excluded.
The archive has 136 entries / 443,335 bytes; runner provenance covers 854 paths.
Archive SHA-256: `e333c3a21b65f7d80b3df3b00ad76eb1516f23d8d9ced0964362791935cfa990`.

These are local Windows x64 executions using SDK 10.0.403, private Temurin
21.0.9+10 and TLC release v1.7.4. Hosted CI is not claimed. The frozen runner records
the empty tracked-diff SHA-256. Closeout changes only documentation, status and
retained evidence; executed models/configs, C# tests, runner, inventory and owning
source remain those of the checkpoint. The [independent final review](E03-astra-review.md)
records the approved bounds and artifact hashes.

## Source correspondence and delivered tests

The [reviewed design](E03-shutdown-quiescence-test-design.md) and its
[pre-implementation verdict](E03-astra-design-review.md) preceded code. The
[protocol and contract](../ephemeral-shutdown-quiescence/README.md) and
[source/test crosswalk](../ephemeral-shutdown-quiescence/crosswalk.md) implement
SQ01–SQ07. Existing compiled shutdown fixtures already covered admission/Init,
Closed drain, Stopping abort, late physical attempts, callback dispatch, pins,
commit/lane/continuation handoffs, observer isolation and post-completion surfaces.
Those actual assertions are credited instead of duplicated.

New `StableQuiescenceTests` has two Theory declarations / six expanded rows.
Four hold real observation-timer Dispose across either stable-zero taking or
cancellation-detached observer-finally taking, independently crossing success and
failure. The infinite observer remains pending with one cleanup owner while Dispose
is held. Successful cleanup permits cached Completed without another clock read;
failure becomes a permanent positive ShutdownFaulted obligation. The timer disposes
exactly once and the stop delegate runs once.

Two rows enter a real retention sweep and hold its first dependency read. Producer
disposal and stop-worker return are controlled separately. While sweep and worker
are both held, zero-budget observation captures exactly two owners before temporary
reporting ownership. After worker release, a bounded count predicate waits for an
actual gate-synchronized count of one. A captured late trampoline performs no clock
read or rearm. Releasing the sweep permits Completed, or its deliberate dependency
failure becomes sticky ShutdownFaulted. These are labeled internal component tests;
the existing authored/public engine suites provide complementary execution evidence.

The production controls run in separate detached task-created checkouts. Marking
done immediately after acquiring zero-path cleanup makes both stable-zero rows
return Completed prematurely; the two observer-finally adjacent controls still pass.
Releasing the sweep callback lease before Enforce makes both sweep rows observe one
owner instead of two. Specific assertion diagnostics are required; hangs and cleanup
failures are not credit. Original source bytes are restored and hashed in finally.
All task-created mutation checkouts were verified restored and removed.

## Review corrections, integration and limits

Astra required distinct report-lease disposal and outer observer finally, since the
last report release can win stable-zero timer taking. Timer registration and setup
lease disposal are also separate. The final witnesses pin both take winners and
the report-zero order. The atomic source gate's debit/zero/Take/cleanup-Own operation
is preserved rather than split into an invented race.

Observer cancellation and deadline inputs are independent of consumed protocol
flags; cross-observer cancellation and invented deadline mutations challenge this
oracle. Cached Completed calls return atomically. The precedence witness interrupts
an admitted observer before completion and observes afterward. The isolation witness
shows a later second observer joining the continuing stop; the existing C# isolation
test supplies the stronger schedule with both already waiting. Direct-stop origin
is recorded when Open actually transitions to Stopping. The fault resting state is
limited to drained real work plus the permanent sentinel, retaining independent
internal enabledness and deadlock detection.

An early all-actor model completed a search but lacked these correspondence details;
it receives no final qualification credit. Final searches use three documented work
layouts, each with one finite timer and two observers, separately with and without
accounting faults. They cover timer/start, timer/physical and timer/gated-callback
interactions, not simultaneous physical plus gated callback or a full ownership
Cartesian product. Stop-worker return before an existing visible unit fence is a
conservative overapproximation; the real worker awaits fences in its registry
snapshot. Admitted pre-instance work surviving that snapshot is source-reachable.

There is no fairness, liveness, forced user/callback/cleanup return, unbounded arrival,
durable lease, process-recovery or external-effect claim. A body admitted before
Stopping may actually enter afterward; required cancellation dispatch after Stopping
is distinct from forbidden fresh gated callback admission. Faulted incomplete
results are intentionally permanent when accounting proof is lost. No runtime
defect was established and no runtime repair is included.

E03 adds one compiled source / two declarations. Final maintained inventory totals
are 435 physical files / 1,810 declarations and 279 active / 1,122 declarations.
The 866 retired rows and independent disposition digest remain unchanged. Runner
provenance adds shutdown requirements/approval inputs and relevant surface guards.
Next case is E04, queued resource grant versus terminal cancellation, under the
owner's automatic sequential E03–E08 authorization.

Reproduce from the root with a matching SDK:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-shutdown-quiescence -ModuleName EphemeralShutdown
dotnet test tests/OrcaCore.Engine.Ephemeral.Tests -c Release
dotnet test tests/OrcaCore.DeveloperSurface.Guards -c Release --filter 'FullyQualifiedName~RecoveryCrosswalkInfrastructureGuards|FullyQualifiedName~TaskAccountingGuards|FullyQualifiedName~OpenSpecCorpus|FullyQualifiedName~EphemeralShutdown'
```

For intentional negatives, check out the recorded checkpoint and run archived
`controls/run-production-mutations.ps1` with adapted repository/SDK/output parameters.
The manifest distinguishes all deliberate failures from passing normal validation.
