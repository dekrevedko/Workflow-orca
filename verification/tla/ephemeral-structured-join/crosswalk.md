# E05 source and oracle correspondence

| Model action/property | Current source | Executable evidence |
|---|---|---|
| Start/Refill | ScopeReducer.StartScope, StartForEachScope, AdmitForEachItems; stable descriptor offset; active count includes Runnable and Blocked | SelectedForEach_MaxConcurrencyLimitsAdmittedNonterminalFibers and HostPathCeilingTightensNodeAdmissionAndParkedItemKeepsSlot; WideFixedParallel |
| Select/Park/Wake and PathOwnership | FiberScheduler.ApplyPathCeiling/EnqueueResumed; adapter wait/turn boundary; paths are logical runnable grants, not physical permits | CeilingOneAdmitsAuthoredOrderWithDistinctWaits; SaturatedPoolReleasesTurnForRunnableSiblingAndResumesOwner; zero-backoff retry sibling |
| Finish/Decide, AllBeforeJoin | ScopeReducer.RecordChildTerminals/RecordForEachTerminal plus immediate MergeAndResume on final outcome; ordinary failure preserves siblings and admits replacement descriptors | T01 all 24 concrete mixed-failure permutation rows; T03 ordinary-failure refill with waits {0,2} then {0}; FailedBranchWaitsForItsParkedSibling; WaitAllThenFailWaitsForEveryAdmittedItem |
| OrderedResult | FailScope reads authored child/index order; ScopeMergeAdapter orders fixed branches/items independently of completion | T01 two failures 0,2 and one success1; existing success permutations/ordered aggregate and codec isolation |
| Fence/TerminalFence | RunUntilBoundaryAsync status/token checks; public engine commands signal cancellation before queuing terminal mutation; lifetime clears owned waits | T02 8 actual last-body/command schedules, exact token signal and enqueue, public settlement, host Completed; existing cancellation/termination and ancestor CompleteWithin scenario |
| LateCommand/SingleJoin | Completed lifetime refuses terminal command; pruned scope and advanced parent cannot merge again | T02 completed-first returns AlreadyTerminal and retains exactly one merge/continuation; T01 exact counts |
| PrecommitProjectorFailure | FailExecutionBoundary; no ordinary child-failure wait-all credit at this boundary | Existing ThrowingBranchReturnProjectorFailsInstanceObservably; throwing merge is runtime-only credit through ThrowingMergeFailsInstanceObservably |
| NoOrphans | Terminal logical owner transfer/fencing plus CompleteMerge prune guard and wait cleanup | E01–E04 separately retain physical work; this model does not re-prove physical settlement |

T01/T02/T03 are members of `StructuredFiberExecutionPublicTests`, which is compiled.
The similarly named old `StructuredFiberExecutionTests` and core reducer/reference
fixtures remain excluded. Internal router ingress is explicitly internal evidence;
the definitions, handles and management commands use accepted public authoring.

The small model abstracts eligible turn selection rather than encoding the FIFO
cursor or quantum budget. Arbitrary selection overapproximates all safe completion
orders and proves no scheduling fairness. `PrecommitProjectorFailure` conservatively fences
remaining logical work. The final child's synchronous reducer/merge transition is
atomic with respect to other lane commands. Reconcile models a normal loop pass;
under the parked-slot mutation it can wrongly admit pending work and violate the
independent live admission bound. No admission or path limit is claimed globally
across multiple instances.
