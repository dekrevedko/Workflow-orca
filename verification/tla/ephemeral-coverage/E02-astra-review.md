# E02 independent implementation and evidence review

**Approved on 2026-11-27 by Astra 6.2 (`gpt-6.2-astra`).** Within the tested bounds, an expired attempt can keep running while its retry commits the selected result. A shared capacity-one throttle or pool prevents that retry from entering until the older physical wrapper settles and its exact grant releases. A cancellation callback or the capacity-release wrapper can then keep the victim's settlement pending while another instance holds the slot.

I reviewed implementation commit `b0a39d418edeafde3d61917128fdce4d655be8ab`, tree `eaaa144fba1715aa17ab5dc57e6e8868632c679e`, including master `5051a2301ce0fd00674b3857e1701fb2198b11ca`. The final runner recorded the SHA-256 of an empty tracked diff. All 767 source-manifest digests matched the tested worktree. The [earlier design verdict](E02-astra-design-review.md) identifies the pre-implementation design and its original digest.

## Source correspondence and resolved findings

- I traced physical admission, retry eligibility, operation-key retention and detached publication through the adapter. The fixture now mutates attempt one's input to 71 in place and later replaces its local state with 99. Attempt two must enter with 17, the same operation ID and ordinal two. A held-retry cut distinguishes the live root state from the published snapshot. The child schedules verify 22 through their actual branch/item merge and output.
- I checked the timeout transfer against `GovernanceLease.RetainUntil`. The model distinguishes an already-complete wrapped task releasing synchronously before policy evaluation from a retained lease waiting for that task. The first order has a trace in which the rival acquires before the victim evaluates policy. For ordinary outcomes the model observes status after method return. Internal failure publication can occur before local disposal.
- The retry and receipt guards are independent of the contract predicates. The explicit quiescent self-loop requires a settled victim and release by any admitted rival. I checked the corrected traces for delayed due before ready cancellation, a held rival grant at victim settlement, double disposal of a transferred grant after successor entry, and an old return followed by a stale overwrite after the retry applies 22.
- In the two internal ownership schedules I verified that the test awaits the actual cancellation or capacity-release task before checking the other owner's effect on settlement. The victim settles while the rival grant is still held. The public cancellation schedules exercise delayed backoff before its due time and governed retries after a failed acquisition.

## Evidence checked

| Check | Independent result |
|---|---|
| TLC inputs and exploration | I compared both copied modules and the configuration of all 35 profiles against the freeze. Eight normal searches exhausted 744,852 generated and 241,652 distinct states in total, with zero queued. I inspected the action sequences in all 17 witness and ten mutation traces. Each reported exactly its configured invariant violation. |
| Compiled suites | The Release TRX contains 603 distinct passing ephemeral rows, including all 61 credited E02 rows. The selected guard TRX contains all 20 distinct passing rows. The merged inventory records 434 physical files with 1,807 declarations and 278 active files with 1,119 declarations. |
| Production-source negative controls | I independently applied the three recorded source transformations to verify their original and mutant hashes. Both early-release rows observed zero active slots where one was required. All 24 operation-key rows exposed occurrence two in place of occurrence one. All eight shared-root rows exposed retry input 71, with all 16 branch/item controls passing. The archived fixture digest, every failure message and all passing names agree with the mutation manifest. |
| Portable evidence | I reopened the 460,052-byte ZIP, checked all 160 unique entry paths, lengths and digests, and compared every archived TLC log with the reviewed run. The evidence manifest's profile records and credited test names match the runner output and TRXs. |

Qualification covers local safety for one logical victim occurrence, up to two policy attempts and one optional rival. Progress of user code, callbacks and waiters remains unconstrained. E01 supplies the selected election outcome. The capacity-free projection omits the empty release wrapper. Grant-before-lane races remain assigned to E04. Ready cancellation after delayed backoff becomes due is model-level evidence. Host shutdown, durable leases and unbounded schedules remain outside E02. The [coverage ledger](../../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md) leaves E03 pending.

## Reviewed closeout digests

| Artifact | SHA-256 |
|---|---|
| [Implementation report](E02-implementation-evidence.md) | `37a7aacd525cfeeef9f2382d8ddbf5bd7049b314656d2d8c1d2d22583f5d8511` |
| [Evidence manifest](E02-evidence.json) | `abc3982506e8043a4c960c4c2f86c88a5fd381584ebedfd60066b25e29fbe6df` |
| [Source and test crosswalk](../ephemeral-retry-capacity/crosswalk.md) | `417bafd99e1489226d5ca6beb7fb3fcdd972f30f57a19cc438840cd32fa050ca` |
| [Design with closeout status](E02-retry-capacity-test-design.md) | `f1b540be16347111f8d454e1f213de08fa13c8d9a0d9e333c719ce312fa5a88e` |
| [Coverage ledger](../../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md) | `f49984f9529855a056d8faa760f996de1d17b1b9e7ec0f1314f713de90820100` |
| [Qualification archive](evidence/2026-11-27-E02.zip) | `89a8f822624caeb399038c6a11947a2b41775506b544882ef58a6643e83359c3` |
