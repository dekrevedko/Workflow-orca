# Ephemeral receipt collectability assertion

Status: test-only repair with reviewed source and passing local native evidence; the committed successor still requires its own hosted tests. Work stays on `codex/resource-governance-tla-coverage` after `d6a5468d`. Master `9131aacc` was freshly fetched and is integrated; the primary checkout's fifteen unrelated modified files are preserved. Continue checking master and parallel work before review/commit and at least every thirty minutes.

The earlier hosted failure at `d6a5468d` was one surviving dependency marker in the retired/resultless receipt case. Its original artifacts and reviewed rerun remain historical evidence. No heap was retained from that original failure, so its exact retaining path cannot be reconstructed.

A controlled schedule at the existing private `onLaneEvicted` seam reproduces the same premature collectability assertion. The old receipt is settled and its authority retired while the pressure start's lane still owns a host lease. The heap root goes from a `Lane.ProcessAsync`/`TryRemoveLane` worker through `InstanceExecutionLane`, `EphemeralHostLifetime`, its stop delegate, the engine and DI provider to the dependency marker. Synchronous engine disposal is abortive, not a join of this work. This demonstrates a concrete missing fixture boundary without attributing that precise root to the historical CI process.

The fix keeps the original four test identities, weak marker, two full collections, finalizer wait, `NoInlining`, `GC.KeepAlive(handle)`, post-disposal settlement, authority and cancellation assertions. After the original facade starts finish, the fixture submits one trivial operation to a fresh auxiliary ID on the same injected execution lane. It waits for that operation and its blocked eviction callback, observes the old receipt's settlement, verifies host stop is still pending, releases the tail in `finally`, and requires graceful host shutdown to return `Completed` under a failure watchdog before disposal and collection. The callback's ID is known before submission, so ordinary start/snapshot retries never enter this gate. There is no polling, sleep, added collection or retry-until-collected oracle.

`Completed` establishes the host ownership boundary. It is not a promise that every CLR worker epilogue has returned; a survivor after this stronger boundary must be investigated through its root rather than hidden with more collections. No runtime, public API or lifecycle contract changes are intended.

Validation gates:

- [x] Controlled native failure and heap root captured; joined controlled comparison passes.
- [x] Existing four cases pass with the deterministic pending-stop barrier.
- [x] Deliberately retain the registry through the surviving handle while preserving released query semantics; all four cases must fail at the GC assertion, with passing before/restored flanks.
- [x] Repeat the fixed four cases in fresh native processes; run the complete unchanged 691-row Ephemeral selection and relevant shutdown/guard checks.
- [ ] Astra 6.2 approves the exact implementation, raw native evidence and qualification limits.
- [ ] Commit the coherent reviewed fix, push the same branch, and verify its actual-head hosted tests. Keep earlier resource qualification at its recorded source; do not relabel it.

An earlier candidate gated eviction before a public start returned. A baseline timeout exposed the callback's second use on the enqueue-retry caller; that candidate and its incomplete control run receive no final qualification credit. The fresh auxiliary lane removes that cycle. Its boundary proof is separate from the controlled pressure-path heap dump.

Temporary diagnostic sources, native TRXs, the heap dump and full root log are under ignored `.codex-run/gc-receipt-fix/`. Retain compact source patches, traces and test evidence, excluding the heap dump and tool installation. No merge or release is part of this fix.

Local candidate evidence (SDK 10.0.403) is retained in `verification/tla/ephemeral-coverage/receipt-gc-fix-2026-12-01-evidence.zip` and its JSON record. The fixed test SHA-256 is `610d807e481d1c288716042909246efcc0b24c2414bb9d9a794b48e242f98177`: 25 fresh processes/100 focused passing rows, full 691 exact identities passing, 47 contract guards passing, warnings-as-errors build zero warnings/errors, and the GC-only registry-retention control with four failures between two four-pass flanks. The original query/cancellation assertions precede the failing GC assertion in all four mutant cases. Candidate/native checkout is explicitly dirty only for this test file at parent `d6a5468d`; it is not relabeled as a clean committed-head execution.

Final source-bound hosted results are recorded read-only on PR54 and under ignored `.codex-run/gc-receipt-fix/` after the reviewed fix is committed. The earlier R00–R08 packet remains qualified at its recorded source. The heap dump and installed diagnostic tool are deliberately excluded from the compact evidence archive.
