# E07 independent implementation and evidence review

**APPROVE E07 closeout.** Astra 6.2 reviewed tested commit `ec8f15754c0006d21b6df2536a1e978062bb5cce`, tree `37d123a7a6a4b320369147b1283034ca5ccb9fe1`. Integrated master `2e1afcc2f70e71e6554074a785984c8ccb64b121` is an ancestor. The design approval at `7ac5dad98ade629fa613a342143b54ed07569cb3` directly precedes the tested commit. Its parent is the E06 closeout. The approved design and its review match the archived bytes and both Git revisions. The implementation diff adds one active test declaration, preserves the retired dispositions and leaves production source unchanged. [Design approval](E07-astra-design-review.md)

## Runtime evidence

The raw TRXs record 691 ephemeral, 408 core and 47 guard passes. Comparing the ephemeral display names as multisets preserved all 690 E06 rows and added exactly the three-generation test. The standalone 81-row focused run preceded the last test refinement. All 81 names passed again in the frozen full run. The entry baseline records 80 passes. [Runtime evidence and display names](E07-evidence.json)

The fixture obtains two retirement elections through a replay's final pin release. It checks the old direct target while its facade entry and accepted ledger are present, then admits a new instance under the same key. Each replacement's clock handle, armed deadline, firing/disposal counters and duplicate target survive the older cleanup. The receipt and post-notification lifetime checks distinguish observer completion from finishing the retention stamp. The private service timer probe and internal router support these integration observations. [Generation test](../../../tests/OrcaCore.Engine.Ephemeral.Tests/Retention/RetentionInterleavingTests.Generations.cs)

I compared both mutant sources with their frozen originals. Each broadens one cleanup predicate. Each negative TRX has one failure in the new Fact and six passing adjacent rows. Broad router cleanup left the replacement with zero accepted entries where one was required. Broad facade cleanup made the replacement replay report `WasExisting = false`. The restored seven display names all passed, the original source snapshots match Git and the detached mutation worktree is absent. The archived initial harness diagnostics receive no mutation credit.

## Model evidence

The new Age, Count and Combined searches exhausted 937,376, 11,280 and 965,584 distinct states respectively. Each ended with zero queued. I checked all ten witness and eleven mutation outcomes against their configurations and raw traces. The existing eight start and ten retirement profiles also met their separate normal, control, witness and mutation criteria. [Model and bounds](../ephemeral-retention/README.md)

The pinned-receipt trace acquires its pin before the last owner returns and observes the receipt become ready with that pin held. The unpin trace retires its due peer, releases the final pin and retires the protected instance with its original sample and ordinal. In the manual trace B becomes physically ready and receives its stamp while A awaits cleanup, then survives count enforcement. Combined keeps the older ordinal when only the younger ordinal's sample has expired. Reversing policy order in its mutant removes both instances. The two eligibility controls reach enforcement, the repeated-cleanup control executes cleanup twice, and the dropped-effect controls fail against actual retirement and pending-cleanup sets. The frozen enabledness checks quantify over each eligible sample, pending stamp and pending cleanup. [Transition rules](../ephemeral-retention/EphemeralRetentionEligibility.tla) and [independent contract](../ephemeral-retention/RetentionEligibilityContract.tla)

## Integrity and closure

I reopened all 239 archive entries, checked exact names, byte lengths and SHA-256 values against the manifest, and verified the 825,694-byte archive digest. I compared every frozen-source entry, every retained profile input and the three source manifests with Git blobs at the tested commit. The source manifests contain 972, 962 and 962 paths respectively. All three final runner summaries record the tested revision and the empty tracked-diff digest. Local Windows runtime and finite-model qualification cover two modeled IDs and three runtime generations. The new fragment uses fresh enforcement-time samples. External progress, unbounded generation counts, numeric timestamp wrap, hosted CI and durable implementation are outside its formal result.

| Reviewed artifact | SHA-256 |
|---|---|
| [Approved design](E07-start-retention-test-design.md) | `923C1DCEC414A67ED1B163239DB0F09EBDAC3998E89B2E320AE06864DC3763B3` |
| [Design review](E07-astra-design-review.md) | `AAECBADCF8E63849767F8CFA0A6DA240E15E3D645CEDA33D955ACF12A4D6B665` |
| [Manifest](E07-evidence.json) | `58BF5DAF19B785EFACF3B4A375C41AAC7A0BB5DAF32778B1EBD5A952C0981EAF` |
| [Archive](evidence/2026-11-27-E07.zip) | `6D2027E1ECD4CC5D893568B1BFB77984B3D9060078D05E46CB75F55B53CA10FE` |
| [Report with review pending](E07-implementation-evidence.md) | `02F754B84D2158951433F075F578D51AE3209925152521A0A5A8F72EEB860A08` |

This verdict authorizes the report's single pending-status sentence to be updated to record final Astra 6.2 approval. That sentence is the sole authorized projection of the reviewed report bytes. E08 CI wiring and the subsequent area review retain their separate completion criteria.
