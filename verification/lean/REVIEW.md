# Adversarial review of DAG verification

Reviewed the models and harness at `4cb44c60` against the production rules in that
commit. The revised comparisons use the same production code. All runs were local
on Windows with Lean 4.36.0 and .NET SDK 10.0.403.

## Reducer and host cancellation semantics

The original model rejected a fresh cancellation record after a cancellation barrier.
The [reducer](../../src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStateReducer.cs)
checks that the run is Running inside its loop over changed nodes. A second barrier
with no changes can pass when no Pending, Ready or StartAuthorized node remains.

Reproduce the one-node case after `lake build` from this directory.

```powershell
'[4,1,0, 1,1,1,0,0, 1,2,2,1,0, 1,3,3,4,0, 1,4,4,4,0]' | ./.lake/build/bin/dagcheck.exe --runtime
```

The records create the run, admit its child, request cancellation and request
cancellation again at a new version. The child is still awaiting cancellation.
C# returns `[1,4,4,1,3]` and the original Lean model returned `[-1]`. The corrected
model agrees with C#. The corpus also checks an intervening integrity fault.
`repeated_barrier_iff` specifies when the second barrier passes. Reapplying the
same version still fails. A matching operation receipt is handled separately.

The [host](../../src/OrcaCore.Durable.Hosting/Dag/DurableDagRunCancellation.cs)
observes an existing barrier before attempting to append. This example exercises
the reducer directly. It does not show duplicate writes by the normal host API.
Phase 6 subsequently restricted fresh provider appends to Running and retained
historical V1 replay. See the [verification guide](README.md).

## Mutation experiments

Each C# experiment changed one behavior in an isolated source export. The harness
ran on the original source, each rebuilt variant, and the restored source. A build
failure was never counted as detection. The comparisons originally caught 9 of
14 changes. The five survivors below motivated new cases or observations.

| Mutation | How the revised comparison detected it |
| --- | --- |
| Check neither stored token nor granted token on a live request | Submit the correct owner and request with a different token |
| Return the stored receipt version plus one | Compare the returned version and retry after a subsequent commit |
| Report a spent turn as stale | Distinguish the two append failure codes |
| Report a queued request as owner busy | Compare the lease outcome, including contention |
| Traverse only immediate descendants after failure | Use a three-node chain with a strictly transitive descendant |

The nine other mutations also failed the revised comparison. They allowed duplicate
edges, reversed admission priority, ignored output contract, rejected a legal legacy
winner, ignored stream version, removed the terminal barrier, ignored owner identity,
treated expiry as inclusive, or allowed another append on a spent turn.
Both clean comparison runs passed. These are selected faults, not exhaustive coverage.

## Host behavior beyond the comparison

The comparison uses the reducer and the coordinator's join helpers. The workflow
also runs three existing in-memory host tests. On separate mutated copies, each
fault failed its intended test while the other two passed. All three passed before
and after restoration.

| Host mutation | Detecting test |
| --- | --- |
| Change capacity comparison from `>=` to `>` | `Admission_RejectsCopiedReceiptAndRetainsTheOriginalAcrossOrdinalDeferral` |
| Skip validation of an already joined child | `Reconciliation_RejectsContradictoryJoinedOutput_ThenReplaysRestoredOperation` |
| Return stale fence instead of existing on duplicate join | `JoinRace_LostAckThenParentCancellation_ReplaysTheCommittedJoin` |

## Proof sensitivity

For each module, a separate copy changed the executable definition while keeping
the theorem statements and proofs. Lean failed in proof bodies for all five changes.

| Changed definition | Affected guarantee |
| --- | --- |
| Accept a failed topological sort | Strictly increasing rank |
| Allow valid input at full capacity | Selection characterization |
| Reject an existing join after cancellation | Replay decision independent of barrier |
| Advance by two stream versions | Canonical selected admission and coordinate continuity |
| Let a spent ticket append | Fresh write requires an unused turn |

The normal CI job runs the proofs, comparisons and host checks. The mutation
experiments were a one-time review. The results do not certify arbitrary C# edits,
database concurrency, checkpoint corruption handling or fairness.

## Follow-up on the write policy

The new certification test ran against the in-memory provider built with
`DagRunStoreRules.cs` from `ea8ac62c` and with the updated rule. All three
cases supply a fresh operation ID and an otherwise valid cancellation turn.
The old rule accepted two invalid appends. The new rule rejected all three.
The unchanged historical reducer still reads the repeated-barrier example above.

| State before the fresh cancellation | Earlier provider | Updated provider |
| --- | --- | --- |
| Barrier already committed | Accepted | Rejected |
| Barrier followed by an integrity fault | Accepted | Rejected |
| Integrity fault without an earlier barrier | Rejected | Rejected |

The first two cases also replay the original receipt under a later turn and
reuse its identity with changed content. The tests require the original result
version for the exact retry and an integrity conflict for changed content.
