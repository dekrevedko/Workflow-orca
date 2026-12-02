# E06 source correspondence

| Fragment | Owning implementation | Current runtime evidence |
|---|---|---|
| Register, cleanup, rewind and exact generation | InMemoryExecutionStateAdapter.ResumeTimerFiberAsync, RuntimeTimerRecord, WorkflowInstance.FireDelayAsync | T03 ghost wait, replacement deadline, unchanged retained sibling; automatic Delay retry and E04 fresh block grant |
| Peer reservation after compensation | EphemeralRoutingIndex.Reserve/FindUniqueOwner and instance CancelWait | T03 competing same-definition dynamic wait |
| Attempt progress | ExecuteStepAsync after physical capacity admission | T05 step; E04 metadata remains until admission |
| Child and merge progress | HandleBranchReturn and MergeAndResume after committed reducer | T05 pure child and empty ForEach merge isolate each stamp |
| Event progress | ResumeFiberAsync finally when EventCommitted | Existing wait ownership schedules; T01 metadata and T02 successor identity |
| Timeout commit, current failure graph and reservation | FailTimedOutWaitAsync, RuntimeWaitRecord.TimeoutCommitted, WorkflowInstance.FireWaitTimeoutAsync | T04 actual fault/cancel/terminate unwind cuts; T07 indexed outcome/refill; T08 both shapes and resolution orders |
| Host/instance cancellation outer marker | Lifetime.IsStoppingCancellation and RuntimeTimerRecord.ProgressCommitted | CancellationAfterTimerProgress actual token and held host timer Dispose before linked token signal |
| Internal batch observer cancellation | EphemeralWorkflowEngine.FireDueTimersCoreAsync complete before snapshot, release only remaining claims | T06 before lane delegation and after actual body admission; fresh callback count and final settlement |

The independent contract derives deadline legality from actual fired generation/time,
fresh selection from the observed admission cut, and preservation from historical
logical commit. It does not use transition mutation flags. Mutation profiles target
one named property so a later replay or stale dispatch trace is not hidden by an
earlier related safety violation. Mandatory bookkeeping enabledness is checked in
every profile; external waits and user bodies receive no eventual-return assumption.

Historical wait-ownership models/configs and target-runner semantic inputs remain
unchanged. E06 runs their focused qualification and runner rejection controls afresh;
the full-bound target searches retain their original date/revision, and the six
original joint searches remain inconclusive. This fragment adds no C# refinement proof.
