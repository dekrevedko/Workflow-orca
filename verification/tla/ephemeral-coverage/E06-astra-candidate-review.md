# E06 independent candidate review

**APPROVE the E06 implementation, model and fixture candidates for source freeze and qualification.** Reviewed on 2026-11-27 in the working tree based on `efc2694ceb93e2bf2a9fe56c544301a1ac9a9142`. The final independent verdict and task 3.4 remain open.

## Runtime and model

The nine compiled regression declarations exercise 31 cases. The draft `current-31.trx` records 31 executed and passed. The reviewed changes preserve inbound causation and distinguish cause-only redelivery conflicts, compensate speculative wait and timer registrations before progress, fence already admitted or committed work, preserve the selected scope's timeout reducer, and discharge completed manual timer claims before cancellable observation. The earlier design verdict and three supplements identify the approved schedules and their limits.

In `model-qualified`, TLC completed nine safety searches and returned the designated counterexample for each of fifteen reachability witnesses and eighteen mutations. I checked the corrected counterexample paths. After registration, fault, cleanup and rewind, `KeepMap` has empty active and scheduled sets with adapter generation 1. At the same cut `KeepScheduled` has empty active set, scheduled generation 1 and adapter generation 0. `NoDelayMarker` reaches outer unwind through host cancellation after a commit and reinstates the original timer. Ordinary accepted faults follow the normal failure return. Internal enabledness includes both observer transitions.

The model distinguishes captured callbacks from active service registrations, generation and firing time, reservation ownership and release count, and admitted calls from fresh batch enumeration. Its finite bounds cover two registration generations, one retained sibling, one selected progress site and two batch timers. The compiled rows cover actual metadata and scope result ordering. Fairness, unbounded refinement and durable execution are outside this verdict.

| Reviewed draft input or output | SHA-256 |
| --- | --- |
| EphemeralContinuation.tla | `031C4B9C8B65E2A55FCA60252D7804512040BDE05A2607477E1E78B360596930` |
| ContinuationContract.tla | `AA7908B19105E7EFC5287424DC8D08564FA5AA7B4A6D95FF9F5462A4324DEC5D` |
| profiles.json | `DC731B6C0E7985AD16C0DC934BBC2747891B43A36A17C171616294E0E3EF99AB` |
| model-qualified/results.json | `53CDF68F6FE8A514D341F501912AAA1FE988E59A052F637213EFF7DDDF60E344` |
| model-qualified/source-manifest.json | `D2E51D0875FF6A1DF10E6E117E84726A7F48C6D6591AB97C0AAC4692D4EAEB5A` |

## Fixture approval and historical reconstruction

The twelve API candidates yield one added get-only nullable property on `EventEnvelope`. The current guard validates the whole core API, removes the one reviewed row within its enclosing type and recovers the previous digest `b162c650b7dfae35561ab3de3bb437e2e2eb0fcbe3a6c021e6565dfeceab1cd6` before older projections. The package source inventory changes only the core and ephemeral engine entries. I compared the twelve draft package DLLs with their corresponding Release outputs.

The UTF-8 provenance record has 247 requirements rows and 66,201 bytes, SHA-256 `9647860cda14442e4122b4203caa159315569272d80a1e79ff7e65ddb9810a82`. Removing the four reviewed additions recovers the 243-row predecessor. All fifteen prior canonical content rows are preserved. The whole current sixteen-row content digest is `eee9be8bae4582ff9adaedac3e8f387d2e05577091f46ba0a25a0fc74c3820f5`. The guard compares the new capability's content with the exact checkpoint revision before projecting its row out and recovers `dd6bc5d37dfa6ec407cdec628201377243a9d57f0f2b6a2cdec9e2bf88999a36` before the older checks. The execution guard binds the reviewed task text, exact stage identities, design digest and schema. The completed phase requires the checked final task, completed stages, a matching final verdict digest and completed task inventory. The draft integrated guard run recorded six passes.

| Applied fixture or reviewed guard | SHA-256 |
| --- | --- |
| OrcaCore.api.txt | `6163324BEF696547DA680A5128FFA96CA7C65E7F32050A155B21B2F594A48FB1` |
| package-source-provenance.json | `9B1D8086ACD189F0C52597045CE1E6699E542E6A0D1F8D2B67B97CF832CD9674` |
| openspec-provenance-checkpoint.json | `7A0D08362F1FECC87C617941D335AB987D9DFD15289202FD627E0ABFFD967CA6` |
| e06-openspec-provenance-2026-11-27.md | `A9D5EE132B2B0CA3F9EBAE67DC7B81FC4FFD5AC186B6EC0ADED51B4B8CE705A7` |
| OpenSpecCorpusGuards.EphemeralContinuation.cs | `6D170673B5FBBE268EFEB41B6FDB4E5356DF8AB7D04F2E54D44A58A2278BB9A0` |
| DagStreamIdentitySliceGuards.cs | `74C38F5F32F0858A875344BC90B8AC7676CBC5D5170B94F07FAE31669219A788` |

Final review requires the frozen revision, rebuilt packages and fixture comparisons, frozen runtime, guard and model records, actual production repair-removal controls, and verified portable evidence. The original wait-pilot results retain their historical revision and qualifications. The durable causation projection remains a later-area issue.
