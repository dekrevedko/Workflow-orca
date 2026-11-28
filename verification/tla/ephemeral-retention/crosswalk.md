# E07 source correspondence

| Model boundary | Current owner | Actual C# evidence |
|---|---|---|
| Terminal/physical return, receipt ready atomically | EphemeralInstanceLifetime.TryAccept/Release/CompleteFinalSettlement | SettlementReceipt logical timeout, concurrent observers, passive receipt and E01–E03 physical ownership |
| Outside-gate sample, inside-gate stamp ordinal | EphemeralRetentionCoordinator.Changed; EphemeralRetentionIndex.NeedsStamp/Stamp | DelayedSettlementSample, SweepSampledBeforeWrap and exact timestamp-boundary rows |
| Pin removal/restoration of eligible membership | Lifetime.TryPin/Release; Index.SetPinned | AdmittedQuery_PinsThroughDetachment and LastUnpinRestoresTheOriginalAgeAndOrdinal |
| Age-first then oldest-eligible count | Index.Select | BulkExpiryPreservesYoungerPinnedAndUnsettledInstances; host-wide count across definitions; delayed sample order |
| Manual select before stamp and cleanup outside gate | Lifetime.SelectRetirement/TakeCleanup/FinishCleanup | ManualRetirementFreesCapacityBeforeItsCleanupRuns; held replay cleanup |
| Actual payload and binding cleanup by exact ID | Facade.ForgetPublishedInstance; Router.ForgetAcceptedInstance; Engine retirement cleanup | StartKeyRetirement_TwoReusesPreserveReplacementTimerLedgerAndOriginalReceipts |

The new fragment starts after acceptance and omits start keys. Existing
StartIdempotency's four callers/two keys and StartKeyRetirement's two callers and
old/replacement IDs retain that distinct scope. E07 reruns all eighteen profiles.
The new runtime Fact uses three IDs and two retire/reuse cycles, checks old direct
admission before its facade entry disappears, and holds old cleanup while a new
accepted event owns a physical service clock handle. It compares that wrapper's
identity, absolute due time, arm count, firing and disposal across cleanup. These
are clock-handle observations, not a claim about an unexposed runtime timer token.

The source can finish a receipt before retention Changed returns. The runtime row
therefore awaits final receipt, post-notification lifetime settlement and timer
dispatcher idle before advancing its clock. Clock time stays fixed while cleanup
is held. Both cleanup gates open before all replay/clock workers and host shutdown
are drained in finally. Physical records are asserted before terminal cleanup can
hide an incorrect release. Selected old generations reject direct routing even
while their old accepted ledger row still awaits cleanup.

No runtime fix, native result, durable behavior, post-retirement deduplication,
effect-safe retry, unbounded generation proof or memory/performance bound follows.
