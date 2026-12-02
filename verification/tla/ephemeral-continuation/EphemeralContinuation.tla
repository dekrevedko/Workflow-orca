--------------------------- MODULE EphemeralContinuation ---------------------------
EXTENDS Naturals, FiniteSets
CONSTANTS Mode, Mutation
VARIABLE s
C == INSTANCE ContinuationContract
ProgressMode == Mode \in {"Attempt","Child","Merge","Event","Timeout"}
Init == s = [
  phase |-> "ready", graph |-> 0, wait |-> 0, active |-> {}, scheduled |-> {}, map |-> 0,
  oldCaptured |-> FALSE, oldRejected |-> FALSE, rejectBeforeNew |-> FALSE,
  firedGeneration |-> 0, firedAt |-> 0, clock |-> 0, retried |-> FALSE,
  escaped |-> FALSE, peer |-> FALSE, peerEver |-> FALSE,
  unrelatedStarted |-> Mode = "Retained", unrelatedHeld |-> Mode = "Retained",
  unrelatedResolved |-> FALSE, logical |-> FALSE, stamp |-> FALSE,
  progressCalls |-> 0, marker |-> FALSE, timeoutMarker |-> FALSE,
  eligible |-> Mode = "Timeout", reserved |-> Mode = "Timeout", releases |-> 0,
  stop |-> "None", status |-> "Running", originalActive |-> Mode # "Batch",
  hostLive |-> FALSE, genericRetried |-> FALSE,
  claims |-> {}, batchScheduled |-> {}, completed |-> {}, fresh |-> {},
  enumerations |-> [i \in {1,2} |-> 0],
  calls |-> [i \in {1,2} |-> 0], observerCancelled |-> FALSE, admitted |-> FALSE,
  bodyCancelled |-> FALSE, batchPre |-> FALSE, batchPost |-> FALSE]
Begin == /\ s.phase = "ready"
  /\ s' = IF Mode = "Batch"
          THEN [s EXCEPT !.phase = "batchQueued", !.claims = {1,2}, !.batchScheduled = {1,2}]
          ELSE [s EXCEPT !.phase = IF ProgressMode THEN "progress"
                                     ELSE IF Mode = "Retained" THEN "exposed" ELSE "register",
                         !.graph = 1, !.originalActive = FALSE, !.eligible = FALSE]
Register == /\ s.phase = "register" /\ Mode \in {"Wait","Delay"}
  /\ s' = IF Mode = "Wait"
          THEN [s EXCEPT !.wait = s.graph, !.phase = "exposed"]
          ELSE [s EXCEPT !.active = @ \cup {s.graph}, !.scheduled = @ \cup {s.graph},
                         !.map = s.graph, !.oldCaptured = @ \/ s.graph = 1, !.phase = "exposed"]
ReturnWithoutFault == /\ s.phase = "exposed"
  /\ s' = [s EXCEPT !.phase = "waiting", !.status = "Returned"]
ThrowBeforeProgress == /\ s.phase = "exposed" /\ ~s.escaped
  /\ s' = [s EXCEPT !.phase = "cleanup", !.escaped = TRUE, !.stop = "Ordinary"]
CleanupWait == /\ s.phase = "cleanup" /\ s.wait # 0 /\ Mutation # "KeepWait"
  /\ s' = [s EXCEPT !.wait = 0]
CleanupDelay == /\ s.phase = "cleanup" /\ (s.active # {} \/ s.scheduled # {} \/ s.map # 0) /\ Mutation # "KeepDelay"
  /\ s' = [s EXCEPT !.active = {}, !.scheduled = IF Mutation = "KeepScheduled" THEN @ ELSE {},
                    !.map = IF Mutation = "KeepMap" THEN @ ELSE 0]
Rewind == /\ s.phase = "cleanup"
  /\ (s.wait = 0 \/ Mutation = "KeepWait")
  /\ ((s.active = {} /\ s.scheduled = {} /\ s.map = 0) \/ Mutation = "KeepDelay" \/
       (Mutation = "KeepScheduled" /\ s.active = {} /\ s.map = 0) \/
       (Mutation = "KeepMap" /\ s.active = {} /\ s.scheduled = {}))
  /\ s' = [s EXCEPT !.phase = "retryReady", !.graph = 0, !.originalActive = TRUE,
                    !.retried = TRUE,
                    !.unrelatedHeld = IF Mutation = "DropUnrelated" THEN FALSE ELSE @]
PeerReserve == /\ Mode = "Wait" /\ s.phase \in {"cleanup","retryReady"} /\ s.wait = 0 /\ ~s.peer
  /\ s' = [s EXCEPT !.peer = TRUE, !.peerEver = TRUE]
PeerDrop == /\ s.peer /\ s' = [s EXCEPT !.peer = FALSE]
Retry == /\ s.phase = "retryReady" /\ ~s.peer
  /\ s' = [s EXCEPT !.phase = IF ProgressMode THEN "progress"
                              ELSE IF Mode = "Retained" THEN "exposed" ELSE "register",
                    !.graph = 2, !.originalActive = FALSE]
ClockOld == /\ Mode = "Delay" /\ s.phase = "waiting" /\ s.clock = 0
  /\ s' = [s EXCEPT !.clock = 1]
ClockNew == /\ Mode = "Delay" /\ s.phase = "waiting" /\ s.clock = 1
  /\ s' = [s EXCEPT !.clock = 2]
OldCallback == /\ Mode = "Delay" /\ s.phase = "waiting" /\ s.clock >= 1 /\ s.oldCaptured
  /\ s' = IF 1 \in s.active /\ s.map # 0
          THEN [s EXCEPT !.oldCaptured = FALSE, !.firedGeneration = s.map, !.firedAt = s.clock,
                         !.active = {}, !.scheduled = {}, !.map = 0,
                         !.phase = "done", !.status = "Returned"]
          ELSE [s EXCEPT !.oldCaptured = FALSE, !.oldRejected = TRUE, !.rejectBeforeNew = s.clock = 1]
NewCallback == /\ Mode = "Delay" /\ s.phase = "waiting" /\ s.map = 2 /\ s.clock = 2
  /\ s' = [s EXCEPT !.active = {}, !.scheduled = {}, !.map = 0,
                    !.phase = "done", !.status = "Returned", !.firedGeneration = 2, !.firedAt = s.clock]
DeliverWait == /\ Mode = "Wait" /\ s.phase = "waiting" /\ s.wait = s.graph
  /\ s' = [s EXCEPT !.wait = 0, !.phase = "done"]
DeliverRetained == /\ Mode = "Retained" /\ s.phase = "waiting"
  /\ s' = [s EXCEPT !.unrelatedHeld = FALSE, !.unrelatedResolved = TRUE, !.phase = "done"]
CommitProgress == /\ ProgressMode /\ s.phase = "progress"
  /\ s' = [s EXCEPT !.logical = TRUE, !.progressCalls = @+1,
                    !.stamp = Mutation # "RewindProgress", !.phase = "committed",
                    !.timeoutMarker = Mode = "Timeout" /\ Mutation # "RestoreTimeout",
                    !.reserved = IF Mode = "Timeout" /\ Mutation = "EarlyRelease" THEN FALSE ELSE @,
                    !.releases = IF Mode = "Timeout" /\ Mutation = "EarlyRelease" THEN @+1 ELSE @]
GenericTimeoutEscape == /\ Mode = "Timeout" /\ s.phase = "progress" /\ ~s.escaped
  /\ s' = [s EXCEPT !.phase = "genericRetry", !.eligible = TRUE, !.escaped = TRUE]
GenericTimeoutRetry == /\ s.phase = "genericRetry"
  /\ s' = [s EXCEPT !.phase = "progress", !.eligible = FALSE, !.genericRetried = TRUE]
SuccessfulProgress == /\ s.phase = "committed"
  /\ s' = [s EXCEPT !.phase = IF Mode = "Timeout" THEN "release" ELSE "done", !.status = "Returned"]
Fault(kind) == /\ s.phase = "committed" /\ ~s.retried
  /\ s' = [s EXCEPT !.phase = "unwind", !.stop = kind, !.hostLive = kind = "HostGate"]
ClassifyFault == /\ s.phase = "unwind"
  /\ s' = IF ~s.stamp
          THEN [s EXCEPT !.phase = "cleanup"]
          ELSE [s EXCEPT !.phase = IF s.stop = "Ordinary" THEN
                         (IF Mode = "Timeout" THEN "release" ELSE "observed") ELSE "outer",
                 !.marker = Mutation # "NoDelayMarker",
                 !.status = IF s.stop = "Ordinary" \/ (s.stop = "HostGate" /\ Mutation = "HostAsFailure")
                            THEN "Failed" ELSE "PendingTerminal"]
OuterUnwind == /\ s.phase = "outer"
  /\ s' = IF Mode = "Timeout"
          THEN [s EXCEPT !.phase = "release", !.eligible = ~s.timeoutMarker,
                 !.status = IF s.timeoutMarker THEN @ ELSE "Waiting"]
          ELSE [s EXCEPT !.phase = "observed", !.originalActive = ~s.marker,
                 !.status = IF s.marker THEN @ ELSE "Waiting"]
ReleaseTimeout == /\ s.phase = "release"
  /\ s' = [s EXCEPT !.phase = "observed", !.reserved = Mutation = "LeakRelease",
                    !.releases = IF Mutation = "LeakRelease" THEN @ ELSE @ + (IF Mutation = "DoubleRelease" THEN 2 ELSE 1)]
ObserveUnwind == /\ s.phase = "observed"
  /\ s' = [s EXCEPT !.phase = "done", !.status = IF s.status = "PendingTerminal" THEN "Cancelled" ELSE @]
BatchCancelBefore == /\ s.phase = "batchQueued"
  /\ s' = [s EXCEPT !.observerCancelled = TRUE, !.batchPre = TRUE, !.phase = "batchAbort"]
BatchEnter == /\ s.phase = "batchQueued"
  /\ s' = [s EXCEPT !.phase = "batchAdmitted", !.admitted = TRUE, !.calls[1] = @+1, !.enumerations[1] = @+1]
BatchCancelAfter == /\ s.phase = "batchAdmitted"
  /\ s' = [s EXCEPT !.observerCancelled = TRUE, !.batchPost = TRUE,
                    !.bodyCancelled = Mutation = "CancelAdmitted", !.phase = "batchReturned"]
BatchReturn == /\ s.phase = "batchAdmitted"
  /\ s' = [s EXCEPT !.phase = "batchReturned"]
BatchDischarge == /\ s.phase = "batchReturned"
  /\ s' = [s EXCEPT !.completed = @ \cup {1}, !.phase = "batchObserve",
                    !.batchScheduled = IF Mutation = "KeepCompleted" /\ s.observerCancelled THEN @ ELSE @ \ {1},
                    !.claims = @ \ {1}]
BatchObserve == /\ s.phase = "batchObserve"
  /\ s' = [s EXCEPT !.phase = IF s.observerCancelled THEN "batchAbort" ELSE "batchDrain"]
BatchDrain == /\ s.phase = "batchDrain" /\ 2 \in s.claims /\ 2 \in s.batchScheduled
  /\ s' = [s EXCEPT !.calls[2] = @+1, !.enumerations[2] = @+1, !.completed = @ \cup {2},
                    !.claims = {}, !.batchScheduled = {}, !.phase = "done"]
BatchRelease == /\ s.phase = "batchAbort"
  /\ s' = [s EXCEPT !.claims = IF Mutation = "KeepClaim" THEN {2} ELSE {},
                    !.batchScheduled = IF Mutation = "DropPending" THEN @ \ {2} ELSE @,
                    !.phase = "batchRetry"]
BatchFresh == /\ s.phase = "batchRetry"
  /\ LET selected == s.batchScheduled \ s.claims IN
      s' = [s EXCEPT !.fresh = selected,
              !.enumerations = [i \in {1,2} |-> s.enumerations[i] + (IF i \in selected THEN 1 ELSE 0)],
              !.calls = [i \in {1,2} |-> s.calls[i] + (IF i \in selected \ s.completed THEN 1 ELSE 0)],
              !.completed = @ \cup selected, !.batchScheduled = @ \ selected,
              !.claims = {}, !.phase = "freshDone"]
Internal == Begin \/ Register \/ CleanupWait \/ CleanupDelay \/ Rewind \/ Retry \/
  CommitProgress \/ GenericTimeoutRetry \/ ClassifyFault \/ OuterUnwind \/ ReleaseTimeout \/
  BatchEnter \/ BatchDischarge \/ BatchRelease \/ BatchFresh \/ BatchDrain \/ BatchObserve \/ ObserveUnwind
Quiescent == ~ENABLED Internal /\ UNCHANGED s
Next == Internal \/ ReturnWithoutFault \/ ThrowBeforeProgress \/ PeerReserve \/ PeerDrop \/
  ClockOld \/ ClockNew \/ OldCallback \/ NewCallback \/ DeliverWait \/ DeliverRetained \/
  GenericTimeoutEscape \/ SuccessfulProgress \/ ObserveUnwind \/
  (\E kind \in {"Ordinary","Instance","HostGate"} : Fault(kind)) \/
  BatchCancelBefore \/ BatchCancelAfter \/ BatchReturn \/ BatchObserve \/ Quiescent
Spec == Init /\ [][Next]_s
TypeAndReachability ==
  /\ s.graph \in 0..2 /\ s.wait \in 0..2 /\ s.map \in 0..2
  /\ s.active \subseteq {1,2} /\ s.scheduled \subseteq {1,2} /\ s.clock \in 0..2
  /\ s.progressCalls \in 0..2 /\ s.releases \in 0..2
  /\ s.claims \subseteq {1,2} /\ s.batchScheduled \subseteq {1,2} /\ s.completed \subseteq {1,2}
  /\ s.calls \in [{1,2} -> 0..2] /\ s.enumerations \in [{1,2} -> 0..2]
  /\ s.fresh \subseteq {1,2}
  /\ ((s.phase \in {"ready","register","cleanup","progress","genericRetry","unwind","outer","release",
                    "batchReturned","batchAbort","batchRetry","batchDrain","batchObserve","observed"} \/
       (s.phase = "retryReady" /\ ~s.peer)) => ENABLED Internal)
NoOrphanOnRewind == C!NoOrphanOnRewind(s)
UnrelatedRetained == C!UnrelatedRetained(s)
WaitBinding == C!WaitBinding(s)
NoEarlyCallback == C!NoEarlyCallback(s)
ReservationHeld == C!ReservationHeld(s,Mode)
PendingBatch == C!PendingBatch(s,Mode)
FreshSelection == C!FreshSelection(s,Mode)
NoReplay == C!NoReplay(s)
ProgressRetained == C!ProgressRetained(s,Mode)
TimeoutArm == C!TimeoutArm(s,Mode)
ExactTimeoutRelease == C!ExactTimeoutRelease(s,Mode)
HostCancellation == C!HostCancellation(s)
AdmittedToken == C!AdmittedToken(s,Mode)
BatchDischarged == C!BatchDischarged(s,Mode)
NoRollback == ~(s.phase = "retryReady" /\ s.retried)
NoPeerAfterRelease == ~(s.peerEver /\ s.retried /\ s.phase = "waiting")
NoOldRejection == ~(s.rejectBeforeNew /\ s.firedGeneration = 2 /\ s.firedAt = 2)
NoRetained == ~(s.retried /\ s.unrelatedHeld /\ s.phase = "waiting")
NoFaultAfterProgress == ~(s.phase = "done" /\ s.stop = "Ordinary" /\ s.status = "Failed")
NoEventCommit == ~(Mode = "Event" /\ s.logical /\ s.phase = "done")
NoTimeoutFault == ~(Mode = "Timeout" /\ s.phase = "done" /\ s.status = "Failed" /\ s.releases = 1)
NoTimeoutCancellation == ~(Mode = "Timeout" /\ s.phase = "observed" /\ s.stop = "Instance" /\ ~s.reserved)
NoHostGate == ~(s.phase = "done" /\ s.stop = "HostGate" /\ s.hostLive /\ s.status = "Cancelled")
NoBatchPre == ~(Mode = "Batch" /\ s.phase = "freshDone" /\ s.batchPre /\ s.calls[1] = 1 /\ s.calls[2] = 1)
NoBatchPost == ~(Mode = "Batch" /\ s.phase = "freshDone" /\ s.batchPost /\ s.calls[1] = 1 /\ s.calls[2] = 1)
NoGenericRetry == ~(s.genericRetried /\ s.phase = "done" /\ s.releases = 1)
NoSuccessfulProgress == ~(s.logical /\ s.phase = "done" /\ s.status = "Returned")
=============================================================================
