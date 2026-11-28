------------------------- MODULE EphemeralRetryCapacity -------------------------
EXTENDS Naturals, FiniteSets, Sequences
CONSTANTS Capacity, Budget, Delayed, Rival, Mutation
ASSUME Capacity \in {0,1} /\ Budget \in {1,2} /\ Delayed \in BOOLEAN /\ Rival \in BOOLEAN
VARIABLE s
vars == <<s>>
C == INSTANCE RetryCapacityContract
Victim == {1,2}
Owners == {1,2,3}
Outcomes == {"success","failure","excluded","timeout"}
Init == \E first \in Outcomes, second \in (IF Budget = 1 THEN {"success"} ELSE Outcomes) :
  s = [choice |-> [i \in Victim |-> IF i = 1 THEN first ELSE second],
       decision |-> [i \in Victim |-> "none"], admitted |-> {}, written |-> {},
       bodyDone |-> {}, wrapped |-> {}, applied |-> {}, methodDone |-> {},
       context |-> [i \in Victim |-> [operation |-> "none", ordinal |-> 0, input |-> 17]],
       stage |-> "ready", next |-> 1, lane |-> 0, spent |-> 0,
       marker |-> 17, status |-> "none", finalStatus |-> "none", cancelled |-> FALSE, receipt |-> FALSE,
       granted |-> {}, held |-> {}, active |-> 0,
       releases |-> [i \in Owners |-> 0], transferred |-> {}, releaseWork |-> {},
       handoff |-> {}, syncTransfer |-> {}, releasedBeforePolicy |-> FALSE, rivalBeforePolicy |-> FALSE,
       rivalHeldOnReceipt |-> FALSE, cancelStage |-> "none",
       callbacks |-> {}, retryWork |-> FALSE, resourceWork |-> {},
       rivalEntered |-> FALSE, rivalDone |-> FALSE, rivalWrapped |-> FALSE,
       blockedOld |-> FALSE, blockedWrapper |-> FALSE, overlap |-> FALSE,
       returnAfterWinner |-> FALSE, dueBeforeOldReturn |-> FALSE,
       reentryWithReleaseWork |-> FALSE, reentryWithCallback |-> FALSE,
       lateError |-> FALSE]

CanAcquire == Capacity = 0 \/ s.active < 1
Admit ==
  /\ s.stage \in {"ready","resource"} /\ s.lane = 0 /\ s.status = "none"
  /\ s.next \notin s.admitted
  /\ (CanAcquire \/ Mutation = "BypassCapacity")
  /\ LET i == s.next IN
     s' = [s EXCEPT !.admitted = @ \cup {i}, !.lane = i, !.stage = "running",
          !.context[i] = [operation |-> IF Mutation = "ReplaceOperation" /\ i = 2 THEN "replacement" ELSE "victim-operation",
                          ordinal |-> s.spent + 1, input |-> s.marker],
          !.granted = IF Capacity = 1 THEN @ \cup {i} ELSE @,
          !.held = IF Capacity = 1 THEN @ \cup {i} ELSE @,
          !.active = IF Capacity = 1 THEN @ + 1 ELSE @,
          !.overlap = @ \/ (i = 2 /\ 1 \notin s.bodyDone),
          !.reentryWithReleaseWork = @ \/ s.releaseWork # {},
          !.reentryWithCallback = @ \/ s.callbacks # {}]
FailAcquire ==
  /\ s.stage = "ready" /\ s.lane = 0 /\ s.status = "none" /\ ~CanAcquire
  /\ s' = [s EXCEPT !.stage = "resource", !.resourceWork = @ \cup {s.next},
                    !.spent = IF Mutation = "BudgetOnFailedGrant" /\ s.next = 2 THEN @ + 1 ELSE @,
                    !.blockedOld = @ \/ (1 \in s.held /\ 1 \notin s.bodyDone),
                    !.blockedWrapper = @ \/ (1 \in s.held /\ 1 \in s.bodyDone /\ 1 \notin s.wrapped)]
\* Raw E01 selected-outcome input. Timely outcomes require business return; all
\* physical wrappers require that selection before they can finish.
Select(i) ==
  /\ i \in s.admitted /\ s.decision[i] = "none"
  /\ (s.choice[i] = "timeout" \/ i \in s.bodyDone)
  /\ s' = [s EXCEPT !.decision[i] = s.choice[i],
                    !.callbacks = IF s.choice[i] = "timeout" THEN @ \cup {i} ELSE @]
TentativeWrite(i) ==
  /\ i \in s.admitted /\ i \notin s.written
  /\ s' = [s EXCEPT !.written = @ \cup {i},
                    !.marker = IF Mutation = "LeakedAttemptState" THEN 71 ELSE @]
BodyReturn(i, error) ==
  /\ i \in s.written /\ i \notin s.bodyDone
  /\ (error => s.choice[i] = "timeout")
  /\ s' = [s EXCEPT !.bodyDone = @ \cup {i},
       !.returnAfterWinner = @ \/ (i = 1 /\ 2 \in s.applied /\ s.choice[2] = "success"),
       !.blockedWrapper = @ \/ (i = 1 /\ s.stage = "resource" /\ 1 \in s.held),
       !.lateError = @ \/ error]
FinishPhysical(i) ==
  /\ i \in s.bodyDone /\ i \notin s.wrapped /\ s.decision[i] # "none"
  /\ s' = [s EXCEPT !.wrapped = @ \cup {i}]
TransferTimeout(i) ==
  /\ i \in s.admitted /\ s.decision[i] = "timeout" /\ i \notin s.handoff
  /\ s' = [s EXCEPT !.handoff = @ \cup {i},
      !.syncTransfer = IF i \in s.wrapped /\ Capacity = 1 THEN @ \cup {i} ELSE @,
      !.transferred = IF Capacity = 1 THEN @ \cup {i} ELSE @,
      !.releaseWork = IF Capacity = 1 THEN @ \cup {i} ELSE @]
Apply(i) ==
  /\ i = s.lane /\ i \in s.admitted /\ i \notin s.applied
  /\ s.decision[i] # "none"
  /\ IF s.decision[i] = "timeout" THEN i \in s.handoff /\ (i \notin s.syncTransfer \/ i \notin s.held)
                                     ELSE i \in s.wrapped
  /\ LET result == s.decision[i]
         retry == (result \in {"failure","timeout"} \/ (Mutation = "RetryExcluded" /\ result = "excluded")) /\ i < Budget
     IN s' = [s EXCEPT !.applied = @ \cup {i},
       !.marker = IF result = "success" THEN (IF i = 1 THEN 11 ELSE 22) ELSE @,
       !.finalStatus = IF result = "success" THEN "completed" ELSE IF retry THEN "none" ELSE "failed",
       !.stage = IF retry THEN (IF Delayed THEN "backoff" ELSE "ready") ELSE "terminal",
       !.next = IF retry THEN i + 1 ELSE @,
       !.spent = IF retry THEN @ + 1 ELSE @,
       !.retryWork = @ \/ (retry /\ Delayed)]
FinishMethod(i) ==
  /\ s.lane = i /\ i \in s.applied
  /\ LET local == Capacity = 1 /\ i \notin s.transferred IN
     s' = [s EXCEPT !.lane = 0, !.methodDone = @ \cup {i}, !.status = s.finalStatus,
            !.held = IF local THEN @ \ {i} ELSE @,
            !.active = IF local THEN @ - 1 ELSE @,
            !.releases[i] = IF local THEN @ + 1 ELSE @]
BackoffDue ==
  /\ s.stage = "backoff"
  /\ s' = [s EXCEPT !.stage = "ready", !.dueBeforeOldReturn = 1 \notin s.bodyDone]
ReleaseRetained(i) ==
  /\ i \in s.transferred /\ i \in s.held /\ i \in s.wrapped
  /\ s' = [s EXCEPT !.held = @ \ {i}, !.active = @ - 1, !.releases[i] = @ + 1,
                   !.releasedBeforePolicy = @ \/ i \notin s.applied]
FinishReleaseWork(i) ==
  /\ i \in s.releaseWork /\ s.releases[i] > 0
  /\ s' = [s EXCEPT !.releaseWork = @ \ {i}]
ReturnCallback(i) == /\ i \in s.callbacks /\ s' = [s EXCEPT !.callbacks = @ \ {i}]
FinishRetryWork ==
  /\ s.retryWork /\ s.lane = 0 /\ (s.stage \in {"terminal","resource"} \/ 2 \in s.methodDone)
  /\ s' = [s EXCEPT !.retryWork = FALSE]
FinishResourceWork(i) ==
  /\ i \in s.resourceWork /\ s.lane = 0 /\ (s.status # "none" \/ i \in s.methodDone)
  /\ s' = [s EXCEPT !.resourceWork = @ \ {i}]
CancelQueued ==
  /\ s.stage \in {"ready","backoff","resource"} /\ s.next = 2
  /\ s.lane = 0 /\ 2 \notin s.admitted /\ s.status = "none"
  /\ s' = [s EXCEPT !.cancelled = TRUE, !.status = "cancelled", !.stage = "terminal", !.cancelStage = s.stage]
RivalAdmit ==
  /\ Rival /\ Capacity = 1 /\ ~s.rivalEntered /\ s.active = 0
  /\ s' = [s EXCEPT !.rivalEntered = TRUE, !.held = @ \cup {3}, !.granted = @ \cup {3}, !.active = @ + 1,
                    !.rivalBeforePolicy = @ \/ (1 \in s.transferred /\ s.releases[1] = 1 /\ 1 \notin s.applied),
                    !.reentryWithReleaseWork = @ \/ s.releaseWork # {}, !.reentryWithCallback = @ \/ s.callbacks # {}]
RivalReturn == /\ s.rivalEntered /\ ~s.rivalDone /\ s' = [s EXCEPT !.rivalDone = TRUE]
RivalFinish == /\ s.rivalDone /\ ~s.rivalWrapped /\ s' = [s EXCEPT !.rivalWrapped = TRUE]
RivalRelease ==
  /\ s.rivalWrapped /\ 3 \in s.held
  /\ s' = [s EXCEPT !.held = @ \ {3}, !.active = @ - 1, !.releases[3] = @ + 1]
PublishReceipt ==
  /\ ~s.receipt /\ s.status # "none" /\ s.lane = 0
  /\ s.admitted = s.wrapped /\ s.callbacks = {} /\ s.releaseWork = {} /\ ~s.retryWork /\ s.resourceWork = {}
  /\ s' = [s EXCEPT !.receipt = TRUE, !.rivalHeldOnReceipt = 3 \in s.held]

EarlyRelease ==
  /\ Mutation = "EarlyRelease" /\ \E i \in s.transferred :
      /\ i \in s.held /\ i \notin s.wrapped
      /\ s' = [s EXCEPT !.held = @ \ {i}, !.active = @ - 1, !.releases[i] = @ + 1]
DoubleRelease ==
  /\ Mutation = "DoubleRelease" /\ 1 \in s.transferred /\ s.releases[1] = 1 /\ s.held \cap {2,3} # {}
  /\ s' = [s EXCEPT !.active = @ - 1, !.releases[1] = 2]
StalePublication ==
  /\ Mutation = "StalePublication" /\ 1 \in s.bodyDone /\ s.decision[1] = "timeout" /\ 1 \in s.applied
  /\ 2 \in s.applied /\ s.choice[2] = "success" /\ s.returnAfterWinner
  /\ s.marker # 99 /\ s' = [s EXCEPT !.marker = 99]
PrematureReceipt ==
  /\ Mutation = "PrematureReceipt" /\ s.status # "none" /\ ~s.receipt
  /\ s' = [s EXCEPT !.receipt = TRUE]
IgnoreCancellation ==
  /\ Mutation = "IgnoreCancellation" /\ s.cancelled /\ 2 \notin s.admitted /\ CanAcquire
  /\ s' = [s EXCEPT !.admitted = @ \cup {2},
         !.context[2] = [operation |-> "victim-operation", ordinal |-> 2, input |-> s.marker],
         !.granted = IF Capacity = 1 THEN @ \cup {2} ELSE @,
         !.held = IF Capacity = 1 THEN @ \cup {2} ELSE @,
         !.active = IF Capacity = 1 THEN @ + 1 ELSE @]

Internal == (\E i \in Victim : TransferTimeout(i) \/ Apply(i) \/ FinishMethod(i) \/ ReleaseRetained(i)) \/ PublishReceipt
External == Admit \/ FailAcquire \/ BackoffDue \/ CancelQueued \/ RivalAdmit \/ RivalReturn \/ RivalFinish \/ RivalRelease
         \/ FinishRetryWork
         \/ (\E i \in Victim : Select(i) \/ TentativeWrite(i) \/ FinishPhysical(i) \/ ReturnCallback(i) \/ FinishReleaseWork(i) \/ FinishResourceWork(i)
               \/ (\E error \in BOOLEAN : BodyReturn(i,error)))
Quiet == /\ s.receipt /\ s.lane = 0 /\ s.admitted = s.wrapped
         /\ s.callbacks = {} /\ s.releaseWork = {} /\ ~s.retryWork /\ s.resourceWork = {}
         /\ s.held \cap Victim = {} /\ (~s.rivalEntered \/ (s.rivalWrapped /\ 3 \notin s.held))
         /\ UNCHANGED s
Next == Internal \/ External \/ Quiet \/ EarlyRelease \/ DoubleRelease \/ StalePublication \/ PrematureReceipt \/ IgnoreCancellation
Spec == Init /\ [][Next]_vars

TypeAndReachability ==
  /\ s.choice \in [Victim -> Outcomes] /\ s.decision \in [Victim -> Outcomes \cup {"none"}]
  /\ s.admitted \subseteq Victim /\ s.written \subseteq s.admitted /\ s.bodyDone \subseteq s.written
  /\ s.wrapped \subseteq s.bodyDone /\ s.applied \subseteq s.admitted /\ s.methodDone \subseteq s.applied
  /\ s.context \in [Victim -> [operation : {"none","victim-operation","replacement"}, ordinal : 0..3, input : {11,17,22,71,99}]]
  /\ s.lane \in 0..2 /\ s.next \in 1..2 /\ s.spent \in 0..2
  /\ s.marker \in {11,17,22,71,99} /\ s.status \in {"none","completed","failed","cancelled"}
  /\ s.finalStatus \in {"none","completed","failed"}
  /\ s.stage \in {"ready","running","backoff","resource","terminal"}
  /\ s.granted \subseteq Owners /\ s.held \subseteq Owners /\ s.active \in 0..3
  /\ s.releases \in [Owners -> 0..2] /\ s.transferred \subseteq s.admitted
  /\ s.handoff \subseteq s.admitted /\ s.syncTransfer \subseteq s.handoff
  /\ s.cancelStage \in {"none","backoff","ready","resource"}
  /\ s.releaseWork \subseteq s.transferred /\ s.callbacks \subseteq s.admitted
  /\ s.resourceWork \subseteq Victim
  /\ \A b \in {s.cancelled,s.receipt,s.retryWork,s.rivalEntered,s.rivalDone,s.rivalWrapped,
               s.blockedOld,s.blockedWrapper,s.overlap,s.returnAfterWinner,s.dueBeforeOldReturn,
               s.reentryWithReleaseWork,s.reentryWithCallback,s.lateError,s.releasedBeforePolicy,
               s.rivalBeforePolicy,s.rivalHeldOnReceipt} : b \in BOOLEAN
  /\ (C!NeedsInternal(s,Capacity) => ENABLED <<Internal>>_s)
CoordinatesAndBudget == C!CoordinatesAndBudget(s,Budget)
AuthorizedState == C!AuthorizedState(s,Budget)
CapacityProtection == C!CapacityProtection(s,Capacity)
ExactRelease == C!ExactRelease(s)
SettlementSound == C!SettlementSound(s)
QueuedCancellation == C!QueuedCancellation(s)

NoFreeOverlap == ~(s.overlap /\ s.status = "completed" /\ 2 \in s.applied /\ 1 \notin s.bodyDone)
NoBlockedBody == ~(s.blockedOld /\ s.stage = "resource" /\ 1 \notin s.bodyDone)
NoBlockedWrapper == ~(s.blockedWrapper /\ 1 \in s.bodyDone /\ 1 \notin s.wrapped /\ 2 \notin s.admitted)
NoDelayedOverlap == ~(s.dueBeforeOldReturn /\ 2 \in s.admitted /\ 1 \notin s.bodyDone)
NoLateThrow == ~(s.lateError /\ s.returnAfterWinner /\ s.status = "completed")
NoCancellation == ~(s.cancelled /\ s.cancelStage = "backoff" /\ s.receipt /\ 2 \notin s.admitted)
NoFailedRetry == ~(s.choice[1] = "failure" /\ 2 \in s.admitted /\ s.context[2].input = 17 /\ s.status = "completed")
NoExcluded == ~(s.choice[1] = "excluded" /\ s.receipt /\ s.admitted = {1})
NoBudgetOne == ~(s.choice[1] = "timeout" /\ s.status = "failed" /\ s.receipt /\ s.admitted = {1})
NoReleaseReentry == ~(s.reentryWithReleaseWork /\ 3 \in s.held /\ s.releaseWork # {})
NoCallbackReentry == ~(s.reentryWithCallback /\ 3 \in s.held /\ s.callbacks # {})
NoRivalAtSettlement == ~(s.receipt /\ s.rivalHeldOnReceipt /\ s.choice[1] = "timeout" /\ 3 \in s.held /\ ~s.rivalWrapped)
NoCallbackOnly == ~(s.status # "none" /\ s.lane = 0 /\ s.admitted \ s.wrapped = {} /\
                     s.callbacks # {} /\ s.releaseWork = {} /\ ~s.retryWork /\ s.resourceWork = {} /\ 3 \in s.held /\ ~s.receipt)
NoReleaseOnly == ~(s.status # "none" /\ s.lane = 0 /\ s.admitted \ s.wrapped = {} /\
                    s.callbacks = {} /\ s.releaseWork # {} /\ ~s.retryWork /\ s.resourceWork = {} /\ 3 \in s.held /\ ~s.receipt)
NoReadyCancellation == ~(s.cancelled /\ s.cancelStage = "ready" /\ s.receipt /\ 2 \notin s.admitted)
NoResourceCancellation == ~(s.cancelled /\ s.cancelStage = "resource" /\ s.blockedOld /\ s.receipt)
NoReleaseBeforePolicy == ~(s.releasedBeforePolicy /\ s.rivalBeforePolicy /\ 1 \in s.syncTransfer /\ 1 \in s.applied)
=============================================================================
